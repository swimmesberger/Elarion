using Elarion.Sql.Tenancy;
using System.Collections.Concurrent;
using AwesomeAssertions;
using Elarion.Abstractions.Connections;
using Elarion.Abstractions.Messaging;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Connections.Simulation;
using Elarion.Devices;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Migrations;
using Elarion.Tests.SqlTenancy;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.Devices;

/// <summary>What spec 0120 asks of contacts and presence on PostgreSQL beyond the contract: nodes, locks and events.</summary>
[Trait("Category", "Integration")]
public sealed class DevicePresenceTests(PostgreSqlDevicesFixture fixture) : IClassFixture<PostgreSqlDevicesFixture> {
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan Silent = Limit + TimeSpan.FromSeconds(90);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // FR-015, FR-016: ten nodes look at once, and the event is written with the mark.
    [Fact]
    public async Task EachChange_IsMarkedPublishedAndNotedOnce_WhateverTheNumberOfNodes() {
        await using var host = await CreateHostAsync();
        await using var caller = new DeviceCaller(host.Services, "acme");
        var pairing = await PairAsync(caller);
        var limit = new DeviceSilenceLimit(DeviceKindsUnderTest.Limited, Limit);
        caller.Time.Advance(Limit + TimeSpan.FromSeconds(1));
        var store = host.Services.GetRequiredService<IDevicePresenceStore>();

        await Task.WhenAll(Enumerable.Range(0, 10).Select(_ =>
            store.MarkSilentAsync([limit], caller.Now, null, Ct).AsTask()));
        var offlineSince = caller.Now;
        caller.Time.Advance(TimeSpan.FromMinutes(5));
        DeviceContact[] contact = [new(pairing.Device.Id, caller.Now)];
        await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => store.WriteContactsAsync(contact, Ct).AsTask()));

        var events = host.Services.GetRequiredService<PublishedEvents>().All;
        events.Should().HaveCount(2);
        events[0].Should().Be(("acme", new DeviceWentOffline {
            DeviceId = pairing.Device.Id, Kind = DeviceKindsUnderTest.Limited, Name = pairing.Device.Name,
            LastSeenAt = pairing.Device.LastSeenAt!.Value
        }));
        events[1].Should().Be(("acme", new DeviceCameBack {
            DeviceId = pairing.Device.Id, Kind = DeviceKindsUnderTest.Limited, Name = pairing.Device.Name,
            LastSeenAt = caller.Now, OfflineSince = offlineSince
        }));
        (await KindsAsync(caller, pairing.Device.Id)).Should().Equal(DeviceHistoryKinds.CameBack,
            DeviceHistoryKinds.WentOffline, DeviceHistoryKinds.Paired, DeviceHistoryKinds.Created);
    }

    [Fact]
    public async Task AnEventThatCannotBePublished_LeavesTheDeviceUnmarked() {
        await using var host = await CreateHostAsync();
        await using var caller = new DeviceCaller(host.Services, "acme");
        await using var neighbour = new DeviceCaller(host.Services, "other");
        var pairing = await PairAsync(caller);
        host.Services.GetRequiredService<PublishedEvents>().Failing = true;
        var node = PresenceNode.Of(host.Services, caller.Time);

        await node.RunAsync(Silent);
        (await caller.Devices.FindAsync(pairing.Device.Id, Ct))!.Presence.Should().Be(DevicePresence.Online);
        (await KindsAsync(caller, pairing.Device.Id)).Should().NotContain(DeviceHistoryKinds.WentOffline);

        host.Services.GetRequiredService<PublishedEvents>().Failing = false;
        await node.RunAsync(Silent);
        (await caller.Devices.FindAsync(pairing.Device.Id, Ct))!.Presence.Should().Be(DevicePresence.Offline);
        host.Services.GetRequiredService<PublishedEvents>().All.Should().ContainSingle();
    }

    // FR-017, and a contact that arrives while the check has already read the device.
    [Fact]
    public async Task BlockingAndRetiring_PublishNothing() {
        await using var host = await CreateHostAsync();
        await using var caller = new DeviceCaller(host.Services);
        var blocked = await PairAsync(caller);
        var retired = await PairAsync(caller);
        var node = PresenceNode.Of(host.Services, caller.Time);
        await node.RunAsync(Silent);
        var events = host.Services.GetRequiredService<PublishedEvents>();
        events.All.Should().HaveCount(2, "both are offline");

        await caller.Devices.BlockAsync(blocked.Device.Id, Ct);
        await caller.Devices.RetireAsync(retired.Device.Id, Ct);
        await node.RunAsync(Silent);

        events.All.Should().HaveCount(2);
    }

    // FR-009: a handler that holds a device delays neither the others' contacts nor its own for good.
    [Fact]
    public async Task ADeviceAHandlerHolds_IsWrittenLater_AndTheOthersAtOnce() {
        await using var host = await CreateHostAsync();
        await using var caller = new DeviceCaller(host.Services);
        var held = await PairAsync(caller);
        var free = await PairAsync(caller);
        var imported = (await caller.Devices.ImportAsync(new DeviceImport {
            Id = Guid.CreateVersion7().ToString(), Kind = "k", Name = "n", TokenHash = DeviceToken.Hash("x")
        }, Ct)).Value;
        var store = host.Services.GetRequiredService<IDevicePresenceStore>();
        caller.Time.Advance(TimeSpan.FromMinutes(1));
        DeviceContact[] contacts = [
            new(held.Device.Id, caller.Now), new(free.Device.Id, caller.Now), new(imported.Id, caller.Now),
            new("nobody", caller.Now)
        ];

        await using (var scope = host.CreateScope()) {
            await using var unitOfWork = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            await scope.Get<IDevices>().ReportAsync(held.Device.Id, new DeviceReport { SoftwareVersion = "2" }, Ct);
            await scope.Get<IDevices>().RenameAsync(imported.Id, "other", Ct);
            (await store.WriteContactsAsync(contacts, Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(30), Ct))
                .Should().BeEquivalentTo([held.Device.Id, imported.Id]);
            (await SeenAsync(free.Device.Id)).Should().Be(caller.Now);
            await unitOfWork.CommitAsync(Ct);
        }

        (await store.WriteContactsAsync(contacts, Ct)).Should().BeEmpty();
        (await SeenAsync(held.Device.Id)).Should().Be(caller.Now);
        (await SeenAsync(imported.Id)).Should().Be(caller.Now);

        // An older time, as another node may write it, changes nothing.
        await store.WriteContactsAsync([new DeviceContact(free.Device.Id, caller.Now.AddSeconds(-20))], Ct);
        (await SeenAsync(free.Device.Id)).Should().Be(caller.Now);

        async Task<DateTimeOffset?> SeenAsync(string deviceId) {
            return (await caller.Devices.FindAsync(deviceId, Ct))!.LastSeenAt;
        }
    }

    // A history entry needs the device's row, which handlers lock before the status. Waiting for one that is held would hold up
    // all others, or be a deadlock.
    [Fact]
    public async Task ADeviceAHandlerHolds_IsJudgedLater_AndTheOthersAtOnce() {
        await using var host = await CreateHostAsync();
        await using var caller = new DeviceCaller(host.Services);
        var held = (await PairAsync(caller)).Device.Id;
        var free = (await PairAsync(caller)).Device.Id;
        var store = host.Services.GetRequiredService<IDevicePresenceStore>();
        DeviceSilenceLimit[] limits = [new(DeviceKindsUnderTest.Limited, Limit)];
        caller.Time.Advance(Silent);

        await using (var scope = host.CreateScope()) {
            await using var unitOfWork = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            await scope.Get<IDevices>().RenameAsync(held, "other", Ct);
            await store.MarkSilentAsync(limits, caller.Now, null, Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(20), Ct);
            (await PresenceAsync(free)).Should().Be(DevicePresence.Offline);
            // The one who holds it goes on to the row the check looked at.
            await scope.Get<IDevices>().BlockAsync(held, Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(20), Ct);
            await unitOfWork.RollbackAsync(Ct);
        }

        (await PresenceAsync(held)).Should().Be(DevicePresence.Online);
        await store.MarkSilentAsync(limits, caller.Now, null, Ct);
        (await PresenceAsync(held)).Should().Be(DevicePresence.Offline);

        caller.Time.Advance(TimeSpan.FromMinutes(1));
        DeviceContact[] contacts = [new(held, caller.Now), new(free, caller.Now)];
        await using (var scope = host.CreateScope()) {
            await using var unitOfWork = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            await scope.Get<IDevices>().RenameAsync(held, "other", Ct);
            (await store.WriteContactsAsync(contacts, Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(20), Ct))
                .Should().Equal(held);
            await unitOfWork.CommitAsync(Ct);
        }

        (await PresenceAsync(free)).Should().Be(DevicePresence.Online);
        (await store.WriteContactsAsync(contacts, Ct)).Should().BeEmpty();
        (await PresenceAsync(held)).Should().Be(DevicePresence.Online);

        async Task<DevicePresence> PresenceAsync(string deviceId) {
            return (await caller.Devices.FindAsync(deviceId, Ct))!.Presence;
        }
    }

    // FR-012: a node that was replaced while another went on judges nobody by what it did not hear.
    [Fact]
    public async Task ANodeThatStartsNextToAnother_WaitsItsWholeTime() {
        await using var host = await CreateHostAsync();
        await using var caller = new DeviceCaller(host.Services);
        var device = (await PairAsync(caller)).Device.Id;
        await using var peer = fixture.CreatePeer(host, services => services.AddSingleton<TimeProvider>(caller.Time));
        caller.Time.Advance(Silent);

        // The node that heard it was away for longer than the limit, and this one has just started.
        var node = PresenceNode.Of(peer.Services, caller.Time);
        await node.RunAsync(Limit);
        (await caller.Devices.FindAsync(device, Ct))!.Presence.Should().Be(DevicePresence.Online);
        peer.Services.GetRequiredService<DeviceContacts>().Heard(device);
        await node.RunAsync(Limit);

        (await caller.Devices.FindAsync(device, Ct))!.Presence.Should().Be(DevicePresence.Online);
        (await KindsAsync(caller, device)).Should().NotContain(DeviceHistoryKinds.WentOffline);
    }

    // FR-021: what a report says is the caller's to roll back, that the device was there is not.
    [Fact]
    public async Task AReport_IsPartOfTheCallersUnitOfWork_AndItsContactIsNot() {
        await using var host = await CreateHostAsync();
        await using var caller = new DeviceCaller(host.Services);
        var device = (await PairAsync(caller)).Device;
        caller.Time.Advance(TimeSpan.FromMinutes(2));

        await using (var scope = host.CreateScope()) {
            await using var unitOfWork = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            (await scope.Get<IDevices>().ReportAsync(device.Id, new DeviceReport {
                SoftwareVersion = "2", Status = new ValveState(), Entries = [new DeviceReportEntry { Kind = "a" }]
            }, Ct)).IsSuccess.Should().BeTrue();
            await unitOfWork.RollbackAsync(Ct);
        }

        await PresenceNode.Of(host.Services, caller.Time).RunAsync(DevicePresenceService.Tick);
        var read = (await caller.Devices.FindAsync(device.Id, Ct))!;
        read.SoftwareVersion.Should().BeNull();
        read.LastSeenAt.Should().Be(caller.Now - DevicePresenceService.Tick);
        (await caller.Devices.GetStatusAsync<ValveState>(device.Id, Ct)).Should().BeNull();
        (await KindsAsync(caller, device.Id)).Should().NotContain("a");
    }

    // FR-012: while the database is away nobody is judged, and afterwards every device has its whole time.
    [Fact]
    public async Task ANodeThatCouldNotReachTheDatabase_StartsAnew() {
        await using var host = await CreateHostAsync();
        await using var caller = new DeviceCaller(host.Services);
        var device = (await PairAsync(caller)).Device;
        var store = new UnreachableStore(host.Services.GetRequiredService<IDevicePresenceStore>());
        await using var peer = fixture.CreatePeer(host, services => {
            services.AddSingleton<IDevicePresenceStore>(store);
            services.AddSingleton<TimeProvider>(caller.Time);
        });
        var node = PresenceNode.Of(peer.Services, caller.Time);

        await node.RunAsync(TimeSpan.FromMinutes(2));
        store.Reachable = false;
        peer.Services.GetRequiredService<DeviceContacts>().Heard(device.Id);
        var heard = caller.Now;
        await node.RunAsync(TimeSpan.FromMinutes(10));
        store.Reachable = true;
        await node.RunAsync(Limit);
        var read = (await caller.Devices.FindAsync(device.Id, Ct))!;
        read.Presence.Should().Be(DevicePresence.Online);
        read.LastSeenAt.Should().Be(heard, "what was heard meanwhile is kept");
        await node.RunAsync(Silent);
        (await caller.Devices.FindAsync(device.Id, Ct))!.Presence.Should().Be(DevicePresence.Offline);
    }

    // A connection attempt that fails while the host stops is no cancellation, and must not fail the stop.
    [Fact]
    public async Task AStoreThatFailsWhileTheHostStops_DoesNotFailTheStop() {
        var services = new ServiceCollection().AddLogging();
        services.AddElarionInMemoryDevices();
        services.AddSingleton<IDevicePresenceStore>(static _ => throw new TimeoutException());
        services.AddSingleton<IDeviceLinkStore>(static _ => throw new TimeoutException());
        await using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<DeviceContacts>().Heard("a");
        var stopping = new CancellationToken(canceled: true);

        var presence = () => ActivatorUtilities.CreateInstance<DevicePresenceService>(provider).RunOnceAsync(stopping);
        var links = () => ActivatorUtilities.CreateInstance<DeviceLinks>(provider).RunOnceAsync(stopping);

        await presence.Should().NotThrowAsync();
        await links.Should().NotThrowAsync();
    }

    // FR-006: a message on the connection counts, an open connection says what its adapter knows.
    [Fact]
    public async Task AConnection_CountsAsTheAdapterHeardIt() {
        await using var host = await CreateHostAsync();
        await using var caller = new DeviceCaller(host.Services);
        var pairing = await PairAsync(caller);
        await using var peer = fixture.CreatePeer(host, services => {
            services.AddElarionConnections();
            services.AddSingleton<TimeProvider>(caller.Time);
        });
        var identity = (await caller.Credentials.VerifyTokenAsync(pairing.Device.Id, pairing.Token!, Ct))!.Device;
        var connection = new SimulatedClientConnection(pairing.Device.Id, principal: DevicePrincipal.Create(identity)) {
            LastHeardAt = caller.Now
        };
        var ofPerson = new SimulatedClientConnection(pairing.Device.Id) { LastHeardAt = caller.Now.AddYears(1) };
        await peer.Services.GetRequiredService<IClientConnectionRegistry>().RegisterAsync(connection, Ct);
        await peer.Services.GetRequiredService<IClientConnectionRegistry>().RegisterAsync(ofPerson, Ct);
        var node = PresenceNode.Of(peer.Services, caller.Time);

        for (var minute = 0; minute < 6; minute++) {
            await node.RunAsync(TimeSpan.FromMinutes(1));
            connection.LastHeardAt = caller.Now;
        }

        (await PresenceAsync()).Should().Be(DevicePresence.Online);
        await node.RunAsync(Silent);
        (await PresenceAsync()).Should().Be(DevicePresence.Offline, "the connection is open and the device says nothing");
        (await caller.Devices.FindAsync(pairing.Device.Id, Ct))!.LastSeenAt.Should().Be(caller.Now - Silent);

        async Task<DevicePresence> PresenceAsync() {
            return (await caller.Devices.FindAsync(pairing.Device.Id, Ct))!.Presence;
        }
    }

    [Fact]
    public async Task TheLastContacts_AreWrittenWhenTheNodeStops() {
        await using var host = await CreateHostAsync();
        await using var caller = new DeviceCaller(host.Services);
        var pairing = await PairAsync(caller);
        var service = host.Services.GetServices<IHostedService>().OfType<DevicePresenceService>().Single();
        await service.StartAsync(Ct);
        caller.Time.Advance(TimeSpan.FromSeconds(1));
        (await caller.SignsInAsync(pairing.Device.Id, pairing.Token!)).Should().BeTrue();

        await service.StopAsync(Ct);

        (await caller.Devices.FindAsync(pairing.Device.Id, Ct))!.LastSeenAt.Should().Be(caller.Now);
    }

    [Fact]
    public async Task ManyDevices_AreWrittenByOneCallOfATick() {
        await using var host = await CreateHostAsync();
        await using var caller = new DeviceCaller(host.Services);
        await host.ScalarAsync<long>(
            """
            WITH added AS (
                INSERT INTO elarion_devices (device_id, kind, name, state, kind_assigned, credential_generation, created_at)
                SELECT 'many-' || i, 'k', 'n', 1, true, 1, now() FROM generate_series(1, 1000) i RETURNING 1)
            SELECT count(*) FROM added
            """);
        var contacts = host.Services.GetRequiredService<DeviceContacts>();
        for (var i = 1; i <= 1000; i++) contacts.Heard("many-" + i);
        var store = new UnreachableStore(host.Services.GetRequiredService<IDevicePresenceStore>());
        await using var peer = fixture.CreatePeer(host, services => {
            services.AddSingleton<IDevicePresenceStore>(store);
            services.AddSingleton(contacts);
            services.AddSingleton<TimeProvider>(caller.Time);
        });

        await PresenceNode.Of(peer.Services, caller.Time).RunAsync(DevicePresenceService.Tick);

        store.Writes.Should().Be(1);
        (await host.ScalarAsync<long>("SELECT count(*) FROM elarion_device_status WHERE last_seen_at IS NOT NULL"))
            .Should().Be(1000);
    }

    // ---- The only node (ADR-0322) -----------------------------------------------------------------

    [Fact]
    public async Task TheOnlyNode_WritesTheContactsSeldom_AndAnswersThemFromItsMemory() {
        await using var host = await CreateOnlyNodeAsync();
        await using var caller = new DeviceCaller(host.Services);
        var device = await PairAsync(caller);
        var store = new UnreachableStore(host.Services.GetRequiredService<IDevicePresenceStore>());
        await using var peer = fixture.CreatePeer(host, services => {
            OneNode(services);
            services.AddSingleton<IDevicePresenceStore>(store);
            services.AddSingleton(host.Services.GetRequiredService<DeviceContacts>());
            services.AddSingleton<TimeProvider>(caller.Time);
        });
        var service = peer.Services.GetServices<IHostedService>().OfType<DevicePresenceService>().Single();

        for (var contact = 0; contact < 60; contact++) {
            await service.RunOnceAsync(Ct);
            caller.Time.Advance(TimeSpan.FromSeconds(10));
            (await caller.SignsInAsync(device.Device.Id, device.Token!)).Should().BeTrue();
            (await caller.Devices.FindAsync(device.Device.Id, Ct))!.LastSeenAt.Should().Be(caller.Now);
            (await caller.Devices.ListAsync(cancellationToken: Ct)).Items.Should().ContainSingle().Which.LastSeenAt.Should().Be(caller.Now);
        }

        store.Writes.Should().BeInRange(2, 3, "ten minutes are the first contact and one write every five");
        await service.StopAsync(Ct);
        (await host.ScalarAsync<DateTime>("SELECT last_seen_at FROM elarion_device_status")).Should().Be(caller.Now.UtcDateTime);
    }

    // FR-011: what is written is minutes old, and does not count for a device this node hears.
    [Fact]
    public async Task TheOnlyNode_MarksADevice_ByWhatItHeard_AndTellsTheLastContact() {
        await using var host = await CreateOnlyNodeAsync();
        await using var caller = new DeviceCaller(host.Services, "acme");
        var device = await PairAsync(caller);
        var node = PresenceNode.Of(host.Services, caller.Time);
        for (var minute = 0; minute < 14; minute++) {
            await node.RunAsync(TimeSpan.FromMinutes(1));
            (await caller.SignsInAsync(device.Device.Id, device.Token!)).Should().BeTrue();
        }

        var last = caller.Now;
        await node.RunAsync(Limit);
        (await caller.Devices.FindAsync(device.Device.Id, Ct))!.Presence.Should().Be(DevicePresence.Online);
        await node.RunAsync(Silent - Limit);

        (await caller.Devices.FindAsync(device.Device.Id, Ct))!.Presence.Should().Be(DevicePresence.Offline);
        host.Services.GetRequiredService<PublishedEvents>().All.Should().ContainSingle()
            .Which.Event.Should().BeOfType<DeviceWentOffline>().Which.LastSeenAt.Should().Be(last);
        (await caller.SignsInAsync(device.Device.Id, device.Token!)).Should().BeTrue();
        await node.RunAsync(DevicePresenceService.Tick);
        (await caller.Devices.FindAsync(device.Device.Id, Ct))!.Presence.Should().Be(DevicePresence.Online);
    }

    [Fact]
    public async Task AProcessBesideTheOnlyNode_DoesNotMarkWhatThatOneHears() {
        await using var host = await CreateOnlyNodeAsync();
        await using var caller = new DeviceCaller(host.Services);
        var device = await PairAsync(caller);
        await using var peer = fixture.CreatePeer(host, services => {
            OneNode(services);
            services.AddSingleton<TimeProvider>(caller.Time);
        });
        var (old, next) = (PresenceNode.Of(host.Services, caller.Time), PresenceNode.Of(peer.Services, caller.Time));

        for (var contact = 0; contact < 20; contact++) {
            (await caller.SignsInAsync(device.Device.Id, device.Token!)).Should().BeTrue();
            await old.RunAsync(TimeSpan.FromSeconds(30));
            await next.RunAsync(TimeSpan.FromSeconds(30));
        }

        (await KindsAsync(caller, device.Device.Id)).Should().NotContain(DeviceHistoryKinds.WentOffline);

        // The first one is gone, without a word of what it heard last, and so is the device.
        await next.RunAsync(TimeSpan.FromMinutes(7));
        (await caller.Devices.FindAsync(device.Device.Id, Ct))!.Presence.Should().Be(DevicePresence.Offline);
    }

    // What the first one hears is written minutes later, so the second one must not go by its own memory alone.
    [Fact]
    public async Task ADeviceThatGoesBackToTheOtherProcess_IsNotMarkedByTheOneItLeft() {
        await using var host = await CreateOnlyNodeAsync();
        await using var caller = new DeviceCaller(host.Services);
        var device = await PairAsync(caller);
        await using var peer = fixture.CreatePeer(host, services => {
            OneNode(services);
            services.AddSingleton<TimeProvider>(caller.Time);
        });
        await using var atPeer = new DeviceCaller(peer.Services);
        var (old, next) = (PresenceNode.Of(host.Services, caller.Time), PresenceNode.Of(peer.Services, caller.Time));
        // Just after the first one wrote what it heard, which it does every five minutes.
        await RunBothAsync(10);
        (await atPeer.SignsInAsync(device.Device.Id, device.Token!)).Should().BeTrue();
        await RunBothAsync(16);

        (await KindsAsync(caller, device.Device.Id)).Should().NotContain(DeviceHistoryKinds.WentOffline);

        async Task RunBothAsync(int contacts) {
            for (var contact = 0; contact < contacts; contact++) {
                (await caller.SignsInAsync(device.Device.Id, device.Token!)).Should().BeTrue();
                await old.RunAsync(TimeSpan.FromSeconds(16));
                await next.RunAsync(TimeSpan.FromSeconds(16));
            }
        }
    }

    [Fact]
    public async Task ADeviceThatIsUnblocked_IsOnlineWithItsNextContact() {
        await using var host = await CreateOnlyNodeAsync();
        await using var caller = new DeviceCaller(host.Services);
        var device = await PairAsync(caller);
        var node = PresenceNode.Of(host.Services, caller.Time);
        await node.RunAsync(TimeSpan.FromSeconds(20));
        await caller.Devices.BlockAsync(device.Device.Id, Ct);
        caller.Time.Advance(TimeSpan.FromSeconds(2));
        await caller.Devices.UnblockAsync(device.Device.Id, Ct);
        (await caller.Devices.FindAsync(device.Device.Id, Ct))!.Presence.Should().Be(DevicePresence.Unknown);

        (await caller.SignsInAsync(device.Device.Id, device.Token!)).Should().BeTrue();
        await node.RunAsync(DevicePresenceService.Tick);
        (await caller.Devices.FindAsync(device.Device.Id, Ct))!.Presence.Should().Be(DevicePresence.Online);
    }

    private Task<StoreTestHost> CreateOnlyNodeAsync() {
        return fixture.CreateHostAsync(StoreHost.Sql, static services => {
            OneNode(services);
            PublishedEvents.Add(services);
        });
    }

    private static void OneNode(IServiceCollection services) {
        services.AddElarionNodeHints(static options => options.SeveralNodes = false);
    }

    // Many threads note contacts while the entries of devices that are gone are removed.
    [Fact]
    public async Task AContact_IsNotLostWhenItsEntryIsForgotten() {
        var time = new FakeTimeProvider(DateTimeOffset.UnixEpoch.AddYears(50));
        var contacts = new DeviceContacts(time, new LostHints());
        for (var round = 0; round < 2000; round++) {
            contacts.Heard("a");
            foreach (var due in contacts.Due(all: true)) contacts.Written(due);
            time.Advance(TimeSpan.FromHours(2));
            using var start = new Barrier(2);
            List<DeviceContact> found = [];
            await Task.WhenAll(
                Task.Run(() => {
                    start.SignalAndWait(Ct);
                    contacts.Heard("a");
                }, Ct),
                Task.Run(() => {
                    start.SignalAndWait(Ct);
                    found = contacts.Due(all: true);
                }, Ct));
            if (found.Count == 0) found = contacts.Due(all: true);
            found.Should().ContainSingle();
            contacts.Written(found[0]);
            time.Advance(TimeSpan.FromHours(2));
        }
    }

    [Fact]
    public void AHostsConfiguration_WinsOverTheDeclaration_AndLimitsAnyKind() {
        var declared = new DeviceKindDescriptor {
            Name = "a.b", Type = typeof(ValveState), StatusType = typeof(ValveState), OfflineAfter = Limit
        };

        var kinds = new DeviceKinds([declared, declared], Configuration(("A.b", "10m"), ("undeclared", "00:20:00")));

        kinds.Limits.Should().BeEquivalentTo([
            new DeviceSilenceLimit("a.b", TimeSpan.FromMinutes(10)), new DeviceSilenceLimit("undeclared", TimeSpan.FromMinutes(20))
        ]);
        foreach (var wrong in new[] { "soon", "59s", "91d" })
            ((Action)(() => _ = new DeviceKinds([declared], Configuration(("a.b", wrong)))))
                .Should().Throw<InvalidOperationException>().WithMessage("*Elarion:Devices:Kinds:a.b:OfflineAfter*");
        // FR-003.
        ((Action)(() => _ = new DeviceKinds([declared, declared with { Type = typeof(OtherState) }])))
            .Should().Throw<InvalidOperationException>().WithMessage("*declared twice*");

        static IConfiguration Configuration(params (string Kind, string OfflineAfter)[] kinds) {
            return new ConfigurationBuilder().AddInMemoryCollection(kinds.Select(static kind =>
                KeyValuePair.Create<string, string?>($"Elarion:Devices:Kinds:{kind.Kind}:OfflineAfter", kind.OfflineAfter))).Build();
        }
    }

    private Task<StoreTestHost> CreateHostAsync() {
        return fixture.CreateHostAsync(StoreHost.Sql, static services => PublishedEvents.Add(services));
    }

    private static async Task<DevicePairing> PairAsync(DeviceCaller caller) {
        return await caller.PairAsync((await caller.CreateAsync(DeviceKindsUnderTest.Limited)).Id, sendToken: false);
    }

    private static async Task<string[]> KindsAsync(DeviceCaller caller, string deviceId) {
        return [
            .. (await caller.Devices.ListHistoryAsync(deviceId, cancellationToken: Ct)).Items.Select(static entry => entry.Kind)
        ];
    }

    /// <summary>A store whose database can go away.</summary>
    private sealed class UnreachableStore(IDevicePresenceStore inner) : IDevicePresenceStore {
        public bool Reachable { get; set; } = true;

        public int Writes { get; private set; }

        public ValueTask<IReadOnlySet<string>> WriteContactsAsync(IReadOnlyCollection<DeviceContact> contacts,
            CancellationToken cancellationToken) {
            Writes++;
            return Reachable ? inner.WriteContactsAsync(contacts, cancellationToken) : throw new TimeoutException();
        }

        public ValueTask MarkSilentAsync(IReadOnlyCollection<DeviceSilenceLimit> limits, DateTimeOffset now,
            Func<IReadOnlyList<SilentDevice>, CancellationToken, ValueTask<IReadOnlySet<string>>>? confirm, CancellationToken cancellationToken) {
            return Reachable ? inner.MarkSilentAsync(limits, now, confirm, cancellationToken) : throw new TimeoutException();
        }

        public ValueTask DeleteHistoryAsync(DateTimeOffset before, CancellationToken cancellationToken) {
            return Reachable ? inner.DeleteHistoryAsync(before, cancellationToken) : throw new TimeoutException();
        }
    }
}

/// <summary>FR-041: under a store per tenant the mark is in the catalog and the event in the tenant's store.</summary>
[Trait("Category", "Integration")]
public sealed class TenantStoreDevicePresenceTests(PostgreSqlMigrationsFixture fixture)
    : IClassFixture<PostgreSqlMigrationsFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AnActiveTenantGetsTheEvents_AndAnyDeviceItsMark() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var catalog = await fixture.CreateDatabaseAsync(Ct);
        await using var host = TenantHost.Create(services => {
            services.AddLogging();
            services.AddElarionTenantStores(PostgreSqlTenantStores.On(catalog));
            services.AddSeveralNodes();
            services.AddSingleton<TimeProvider>(DeviceClock.Create());
            services.AddElarionPostgreSqlDevices();
            DeviceKindsUnderTest.Add(services);
            PublishedEvents.Add(services);
        });
        await host.MigrateAsync(Ct);
        foreach (var tenant in new[] { "acme", "gone" }) await host.Stores.ProvisionAsync(tenant, cancellationToken: Ct);
        var events = host.Services.GetRequiredService<PublishedEvents>();
        await using var acme = new DeviceCaller(host.Services, "acme");
        await using var gone = new DeviceCaller(host.Services, "gone");
        var ofAcme = await acme.PairAsync((await acme.CreateAsync(DeviceKindsUnderTest.Limited)).Id, sendToken: false);
        var ofGone = await gone.PairAsync((await gone.CreateAsync(DeviceKindsUnderTest.Limited)).Id);
        await host.Stores.SuspendAsync("gone", cancellationToken: Ct);
        var node = PresenceNode.Of(host.Services, acme.Time);

        // The first attempt publishes and then fails to mark, as a crash between the two would.
        await node.RunAsync(TimeSpan.FromMinutes(5));
        events.All.Should().ContainSingle().Which.Tenant.Should().Be("acme");
        (await StatesAsync()).Should().Be(2, "both are marked");

        (await acme.SignsInAsync(ofAcme.Device.Id, ofAcme.Token!)).Should().BeTrue();
        host.Services.GetRequiredService<DeviceContacts>().Heard(ofGone.Device.Id);
        await node.RunAsync(DevicePresenceService.Tick);
        events.All.Should().HaveCount(2);
        events.All[1].Event.Should().BeOfType<DeviceCameBack>().Which.DeviceId.Should().Be(ofAcme.Device.Id);
        (await StatesAsync()).Should().Be(0);

        async Task<long> StatesAsync() {
            await using var session = await host.Services.GetRequiredService<ISqlOwnStoreDatabase>().OpenSessionAsync(Ct);
            return await session.QueryValueAsync<long>(
                $"SELECT count(*) FROM elarion_device_status WHERE offline_since IS NOT NULL", Ct);
        }
    }
}

/// <summary>The events a host published, with the tenant they were published in, as the committed unit of work left them.</summary>
internal sealed class PublishedEvents {
    private readonly ConcurrentQueue<(string? Tenant, IIntegrationEvent Event)> _events = new();

    public bool Failing { get; set; }

    public IReadOnlyList<(string? Tenant, IIntegrationEvent Event)> All => [.. _events];

    public static void Add(IServiceCollection services) {
        services.AddSingleton<PublishedEvents>();
        services.AddScoped<IIntegrationEventBus, Bus>();
    }

    private sealed class Bus(PublishedEvents published, ITenantContext tenant, ISqlSession session) : IIntegrationEventBus {
        public ValueTask PublishAsync<TEvent>(TEvent @event, CancellationToken ct = default)
            where TEvent : IIntegrationEvent {
            session.CurrentTransaction.Should().NotBeNull("an event is published in a unit of work");
            if (published.Failing) throw new InvalidOperationException("The bus is not there.");
            // As the buses do: an event of the system scope belongs to no tenant.
            published._events.Enqueue((tenant.IsSystemScope ? null : tenant.TenantId, @event));
            return ValueTask.CompletedTask;
        }
    }
}
