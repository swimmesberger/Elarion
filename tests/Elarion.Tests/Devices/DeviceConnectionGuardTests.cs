using System.Diagnostics;
using System.Security.Claims;
using AwesomeAssertions;
using Elarion.Abstractions.Connections;
using Elarion.Abstractions.Pipeline;
using Elarion.Connections.Simulation;
using Elarion.Devices;
using Elarion.Identity;
using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.Devices;

/// <summary>
/// The open connections of a device that is blocked, retired or paired again, on another node than the change (spec 0111,
/// FR-030 to FR-032).
/// </summary>
[Trait("Category", "Integration")]
public sealed class DeviceConnectionGuardTests(PostgreSqlDevicesFixture fixture) : IClassFixture<PostgreSqlDevicesFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public enum Change { Block, Retire, PairAgain }

    [Theory]
    [InlineData(StoreHost.Sql, Change.Block)]
    [InlineData(StoreHost.Sql, Change.Retire)]
    [InlineData(StoreHost.Sql, Change.PairAgain)]
    [InlineData(StoreHost.EntityFrameworkCore, Change.Block)]
    public async Task ItsConnections_EndOnAnotherNode_OnceTheChangeIsCommitted(StoreHost kind, Change change) {
        var host = await fixture.GetHostAsync(kind);
        await using var node = await Node.StartAsync(fixture, host);
        await using var caller = new DeviceCaller(host.Services);
        var device = await PairedAsync(caller);
        var neighbour = await PairedAsync(caller);
        var ofDevice = await node.ConnectAsync(DevicePrincipal.Create(device), device.Id);
        // Another principal id than the device's: what counts is who signed in.
        var alsoOfDevice = await node.ConnectAsync(DevicePrincipal.Create(device), "link-2");
        var ofNeighbour = await node.ConnectAsync(DevicePrincipal.Create(neighbour), neighbour.Id);
        var ofPerson = await node.ConnectAsync(Person(device.Id), device.Id);

        await using (var scope = host.CreateScope()) {
            await using var unitOfWork = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            await ChangeAsync(scope.Get<IDevices>(), device.Id, change);
            // Something else the guard has to look at, so that it has looked at all by the time this one ends.
            await EndsAsync(caller, node);
            ofDevice.IsClosed.Should().BeFalse("nothing is committed yet");
            await unitOfWork.CommitAsync(Ct);
        }

        var watch = Stopwatch.StartNew();
        await Eventually(() => ofDevice.IsClosed && alsoOfDevice.IsClosed);
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1));

        ofDevice.CloseReason.Should().Be(ClientConnectionCloseReason.Revoked);
        alsoOfDevice.CloseReason.Should().Be(ClientConnectionCloseReason.Revoked);
        ofNeighbour.IsClosed.Should().BeFalse();
        ofPerson.IsClosed.Should().BeFalse();
    }

    [Fact]
    public async Task WithoutAUnitOfWork_TheyEndToo() {
        var host = await fixture.GetHostAsync(StoreHost.Sql);
        await using var node = await Node.StartAsync(fixture, host);
        await using var caller = new DeviceCaller(host.Services);

        await EndsAsync(caller, node);
    }

    // A device's stream has no connection in the registry.
    [Fact]
    public async Task Spec0141_FR016_AStreamOfABlockedDevice_EndsAsWell_AndIsNotOpenedAgain() {
        var host = await fixture.GetHostAsync(StoreHost.Sql);
        await using var node = await Node.StartAsync(fixture, host);
        await using var caller = new DeviceCaller(host.Services);
        var principal = DevicePrincipal.Create(await PairedAsync(caller));
        using var open = await node.SignIns.OpenAsync(principal, "a stream", Ct);
        open.Should().NotBeNull();

        await caller.Devices.BlockAsync(DevicePrincipal.GetDeviceId(principal)!, Ct);

        await Eventually(() => open!.Ended.IsCancellationRequested);
        (await node.SignIns.OpenAsync(principal, "a stream", Ct)).Should().BeNull();
    }

    [Fact]
    public async Task WhatDoesNotEndTheCredential_LeavesThemOpen() {
        var host = await fixture.GetHostAsync(StoreHost.Sql);
        await using var node = await Node.StartAsync(fixture, host);
        await using var caller = new DeviceCaller(host.Services);
        var device = await PairedAsync(caller);
        var connection = await node.ConnectAsync(DevicePrincipal.Create(device), device.Id);

        await using (var scope = host.CreateScope()) {
            await using var unitOfWork = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            await scope.Get<IDevices>().BlockAsync(device.Id, Ct);
            await unitOfWork.RollbackAsync(Ct);
        }

        await caller.Devices.RenameAsync(device.Id, "South 1", Ct);
        var next = (await caller.Devices.ReplaceTokenAsync(device.Id, cancellationToken: Ct)).Value.Token!;
        (await caller.SignsInAsync(device.Id, next)).Should().BeTrue();
        await caller.IssueAsync(device.Id);

        // The guard takes the notices in order: when it ended this one, it has seen those above.
        await EndsAsync(caller, node);
        node.CheckAll();
        await EndsAsync(caller, node);
        connection.IsClosed.Should().BeFalse();
    }

    // FR-030, the second half: nobody hears the notice.
    [Fact]
    public async Task WhenTheNoticeIsLost_TheyEndWithinAMinute() {
        var host = await fixture.GetHostAsync(StoreHost.Sql);
        await using var node = await Node.StartAsync(fixture, host, static services => {
            services.RemoveAll<ISqlHints>();
            services.AddSingleton<ISqlHints, LostHints>();
        });
        await using var caller = new DeviceCaller(host.Services);
        var device = await PairedAsync(caller);
        var connection = await node.ConnectAsync(DevicePrincipal.Create(device), device.Id);
        var ofPerson = await node.ConnectAsync(Person(device.Id), device.Id);

        await caller.Devices.BlockAsync(device.Id, Ct);
        await Task.Delay(200, Ct);
        connection.IsClosed.Should().BeFalse();
        node.Time.Advance(TimeSpan.FromSeconds(59));
        await Eventually(() => connection.IsClosed);

        connection.CloseReason.Should().Be(ClientConnectionCloseReason.Revoked);
        ofPerson.IsClosed.Should().BeFalse();
    }

    // FR-031: blocked between its sign-in and its registration, when no notice finds the connection.
    [Theory]
    [InlineData(Change.Block)]
    [InlineData(Change.Retire)]
    [InlineData(Change.PairAgain)]
    public async Task AConnectionOpenedMeanwhile_DoesNotStayOpen(Change change) {
        var host = await fixture.GetHostAsync(StoreHost.Sql);
        await using var node = await Node.StartAsync(fixture, host, static services => {
            services.RemoveAll<ISqlHints>();
            services.AddSingleton<ISqlHints, LostHints>();
        });
        await using var caller = new DeviceCaller(host.Services);
        var signedIn = await PairedAsync(caller);
        await ChangeAsync(caller.Devices, signedIn.Id, change);

        var connection = await node.ConnectAsync(DevicePrincipal.Create(signedIn), signedIn.Id);
        var promoted = await node.ConnectAsync(new ClaimsPrincipal(new ClaimsIdentity()), null);
        await node.Registry.PromoteAsync(promoted.Connection.ConnectionId, new ClientConnectionIdentity {
            Principal = DevicePrincipal.Create(signedIn), PrincipalId = signedIn.Id
        }, Ct);

        connection.CloseReason.Should().Be(ClientConnectionCloseReason.Revoked);
        promoted.CloseReason.Should().Be(ClientConnectionCloseReason.Revoked);
    }

    private static async Task ChangeAsync(IDevices devices, string deviceId, Change change) {
        switch (change) {
            case Change.Block:
                (await devices.BlockAsync(deviceId, Ct)).IsSuccess.Should().BeTrue();
                break;
            case Change.Retire:
                (await devices.RetireAsync(deviceId, Ct)).IsSuccess.Should().BeTrue();
                break;
            default:
                var code = (await devices.IssueCodeAsync(deviceId, cancellationToken: Ct)).Value.Code;
                (await devices.PairAsync(new DevicePairingRequest { Code = code }, Ct)).IsSuccess.Should().BeTrue();
                break;
        }
    }

    // A device that signed in with the token it just paired with.
    private static async Task<DeviceIdentity> PairedAsync(DeviceCaller caller) {
        var paired = await caller.PairAsync((await caller.CreateAsync()).Id, sendToken: false);
        return (await caller.Credentials.VerifyTokenAsync(paired.Device.Id, paired.Token!, Ct))!.Device;
    }

    private static async Task EndsAsync(DeviceCaller caller, Node node) {
        var device = await PairedAsync(caller);
        var connection = await node.ConnectAsync(DevicePrincipal.Create(device), device.Id);
        await caller.Devices.BlockAsync(device.Id, Ct);
        await Eventually(() => connection.IsClosed);
    }

    private static ClaimsPrincipal Person(string userId) {
        return new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("sub", userId), new Claim(ClaimTypes.NameIdentifier, userId)], "Cookies"));
    }

    private static async Task Eventually(Func<bool> condition) {
        var watch = Stopwatch.StartNew();
        while (!condition()) {
            watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(15));
            await Task.Delay(5, Ct);
        }
    }

    /// <summary>Another node of the deployment, with connections and what asks about them again.</summary>
    private sealed class Node(StoreTestHost host, OpenSignIns signIns) : IAsyncDisposable {
        public IClientConnectionRegistry Registry => host.Services.GetRequiredService<IClientConnectionRegistry>();

        public OpenSignIns SignIns => signIns;

        public FakeTimeProvider Time => (FakeTimeProvider)host.Services.GetRequiredService<TimeProvider>();

        public static async Task<Node> StartAsync(PostgreSqlDevicesFixture fixture, StoreTestHost host,
            Action<IServiceCollection>? configure = null) {
            var listening = new TaskCompletionSource();
            var peer = fixture.CreatePeer(host, services => {
                services.AddElarionConnections();
                configure?.Invoke(services);
            });
            var signIns = peer.Services.GetRequiredService<OpenSignIns>();
            await using var probe = peer.Services.GetRequiredService<ISqlHints>()
                .Listen(SqlSignInRelay.Channel, new Probe(listening));
            await signIns.StartAsync(Ct);
            await listening.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
            return new Node(peer, signIns);
        }

        public async Task<SimulatedClientConnection> ConnectAsync(ClaimsPrincipal principal, string? principalId) {
            var connection = new SimulatedClientConnection(principalId, principal: principal);
            await Registry.RegisterAsync(connection, Ct);
            return connection;
        }

        public void CheckAll() {
            signIns.Listening();
        }

        public async ValueTask DisposeAsync() {
            await signIns.StopAsync(CancellationToken.None);
            await host.DisposeAsync();
        }
    }

    private sealed class Probe(TaskCompletionSource listening) : ISqlHintListener {
        public void Received(string name) {
        }

        public void Listening() {
            listening.TrySetResult();
        }
    }

    /// <summary>Hints that never arrive.</summary>
    private sealed class LostHints : ISqlHints {
        public void Send(string channel, string name) {
        }

        public IAsyncDisposable Listen(string channel, ISqlHintListener listener) {
            // Only the test's own: a node that hears this looks at everything, which would find the change without the interval.
            if (listener is Probe) listener.Listening();
            return new Nothing();
        }

        private sealed class Nothing : IAsyncDisposable {
            public ValueTask DisposeAsync() {
                return ValueTask.CompletedTask;
            }
        }
    }
}
