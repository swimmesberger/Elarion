using System.Collections.Concurrent;
using AwesomeAssertions;
using Elarion.Abstractions.ClientEvents;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Devices;
using Elarion.Devices.Operations;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.Devices;

/// <summary>The client event <c>devices.changed</c> (spec 0120, FR-039), for every store (FR-042).</summary>
public abstract class DeviceChangedTests {
    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected abstract Task<IServiceProvider> ServicesAsync();

    private protected async Task<ChangedDevices> StartAsync(string? tenant = null) {
        return new ChangedDevices(await ServicesAsync(), tenant);
    }

    [Fact]
    public async Task EveryChangeOfADevice_IsTold_WithItsStateAndPresence() {
        await using var page = await StartAsync();
        var devices = page.Caller.Devices;

        var id = (await page.Caller.CreateAsync(DeviceKindsUnderTest.Limited)).Id;
        (await page.OfAsync(id)).Should().Equal((DeviceState.Pending, DevicePresence.Unknown));
        await devices.RenameAsync(id, "South", Ct);
        (await page.OfAsync(id)).Should().Equal((DeviceState.Pending, DevicePresence.Unknown));
        await page.Caller.IssueAsync(id);
        (await page.OfAsync(id)).Should().BeEmpty("a code changes nothing of what a page shows");
        await page.Caller.PairAsync(id);
        (await page.OfAsync(id)).Should().Equal((DeviceState.Active, DevicePresence.Online));
        await devices.BlockAsync(id, Ct);
        (await page.OfAsync(id)).Should().Equal((DeviceState.Blocked, DevicePresence.Unknown));
        await devices.UnblockAsync(id, Ct);
        (await page.OfAsync(id)).Should().Equal((DeviceState.Active, DevicePresence.Unknown));
        await devices.RetireAsync(id, Ct);
        (await page.OfAsync(id)).Should().Equal((DeviceState.Retired, DevicePresence.Unknown));

        var imported = Guid.CreateVersion7().ToString();
        await devices.ImportAsync(new DeviceImport {
            Id = imported, Kind = "k", Name = "n", TokenHash = DeviceToken.Hash("x")
        }, Ct);
        (await page.OfAsync(imported)).Should().Equal((DeviceState.Active, DevicePresence.Unknown));
    }

    [Fact]
    public async Task Presence_IsToldWhenItChanges_AndAContactAloneIsNot() {
        await using var page = await StartAsync();
        var node = PresenceNode.Of(page.Caller);
        var pairing = await page.Caller.PairAsync((await page.Caller.CreateAsync(DeviceKindsUnderTest.Limited)).Id, sendToken: false);
        await page.Caller.Devices.BlockAsync(pairing.Device.Id, Ct);
        page.Caller.Time.Advance(TimeSpan.FromSeconds(1));
        await page.Caller.Devices.UnblockAsync(pairing.Device.Id, Ct);
        await page.OfAsync(pairing.Device.Id);

        await ContactAsync();
        (await page.OfAsync(pairing.Device.Id)).Should().Equal([(DeviceState.Active, DevicePresence.Online)], "nobody could tell before");
        await ContactAsync();
        (await page.OfAsync(pairing.Device.Id)).Should().BeEmpty();
        await node.RunAsync(TimeSpan.FromMinutes(5));
        (await page.OfAsync(pairing.Device.Id)).Should().Equal((DeviceState.Active, DevicePresence.Offline));
        await ContactAsync();
        (await page.OfAsync(pairing.Device.Id)).Should().Equal((DeviceState.Active, DevicePresence.Online));

        async Task ContactAsync() {
            (await page.Caller.SignsInAsync(pairing.Device.Id, pairing.Token!)).Should().BeTrue();
            await node.RunAsync(TimeSpan.FromSeconds(30));
        }
    }

    [Fact]
    public async Task AReport_IsTold_WhenAVersionOrTheStatusChanged() {
        await using var page = await StartAsync();
        var id = (await page.Caller.PairAsync((await page.Caller.CreateAsync(DeviceKindsUnderTest.Limited)).Id)).Device.Id;
        await page.OfAsync(id);

        (await ReportAsync(new DeviceReport { SoftwareVersion = "1.0" })).Should().Be(1);
        (await ReportAsync(new DeviceReport { SoftwareVersion = "1.0", Uptime = TimeSpan.FromHours(1) })).Should().Be(0);
        (await ReportAsync(new DeviceReport())).Should().Be(0);
        await page.Caller.Devices.ReportAsync(id, new DeviceReport { Status = new ValveState { Open = true } }, Ct);
        (await page.OfAsync(id)).Should().ContainSingle();

        async Task<int> ReportAsync(DeviceReport report) {
            (await page.Caller.Devices.ReportAsync(id, report, Ct)).IsSuccess.Should().BeTrue();
            return (await page.OfAsync(id)).Count;
        }
    }

    // The operator who issued the code waits for the device and reads why it does not come.
    [Fact]
    public async Task ARefusedChip_IsToldForTheDeviceItWantedToBe() {
        await using var page = await StartAsync();
        var chip = "chip-" + Guid.CreateVersion7().ToString("N");
        await page.Caller.PairAsync((await page.Caller.CreateAsync()).Id, hardwareId: chip);
        var wanted = await page.Caller.CreateAsync();
        var code = await page.Caller.IssueAsync(wanted.Id);
        await page.OfAsync(wanted.Id);

        (await page.Caller.Devices.PairAsync(new DevicePairingRequest { Code = code.Code, HardwareId = chip }, Ct))
            .IsSuccess.Should().BeFalse();

        (await page.OfAsync(wanted.Id)).Should().Equal((DeviceState.Pending, DevicePresence.Unknown));
    }

    [Fact]
    public async Task TheDevicesTenant_AndSubscribersInNone_AreTold() {
        await using var page = await StartAsync("acme");

        var id = (await page.Caller.CreateAsync()).Id;
        await page.OfAsync(id);

        page.Events.Published.Where(change => change.Event.Id == id).Select(static change => change.Scope)
            .Should().BeEquivalentTo([ClientEventScope.Tenant("acme"), ClientEventScope.NoTenant]);
    }

    [Fact]
    public async Task MoreThanFiftyDevicesAtOnce_AreOneEventThatTellsToReadAgain() {
        await using var page = await StartAsync("many");
        await page.FlushAsync();
        page.Events.Published.Clear();

        for (var device = 0; device < DeviceChangeFeed.MostChanges + 1; device++) await page.Caller.CreateAsync();
        await page.FlushAsync();

        page.Events.Published.Select(static change => change.Event).Should().HaveCount(2)
            .And.OnlyContain(static change => change.ReadAgain && change.Id == null && change.State == null);
    }
}

/// <summary>A caller in a host whose client events are recorded, on the test's clock.</summary>
internal sealed class ChangedDevices(IServiceProvider services, string? tenant) : IAsyncDisposable {
    public DeviceCaller Caller { get; } = new(services, tenant);

    public RecordedDeviceEvents Events { get; } = (RecordedDeviceEvents)services.GetRequiredService<IClientEventPublisher>();

    /// <summary>Lets the feed's window pass.</summary>
    public async Task FlushAsync() {
        var sending = services.GetRequiredService<DeviceChangeFeed>().Sending;
        if (sending.IsCompleted) return;
        Caller.Time.Advance(DeviceChangeFeed.Window);
        await sending;
    }

    /// <summary>The events of the device since the last call, as a subscriber in no tenant receives them.</summary>
    public async Task<IReadOnlyList<(DeviceState?, DevicePresence?)>> OfAsync(string deviceId) {
        await FlushAsync();
        var told = Events.Published.Where(change => change.Event.Id == deviceId && change.Scope == ClientEventScope.NoTenant)
            .Select(static change => (change.Event.State, change.Event.Presence)).ToList();
        if (tenant is null) Events.Published.Clear();
        return told;
    }

    public ValueTask DisposeAsync() {
        return Caller.DisposeAsync();
    }
}

/// <summary>Keeps the published events in place of the host's publisher.</summary>
internal sealed class RecordedDeviceEvents : IClientEventPublisher {
    public ConcurrentQueue<(DeviceChanged Event, ClientEventScope Scope)> Published { get; } = new();

    /// <summary>The module's topics, with this publisher in place of the one that sends.</summary>
    public static IServiceCollection Add(IServiceCollection services) {
        DevicesModuleElarionModuleServices.ConfigureDefaultServices(services);
        services.RemoveAll<IClientEventPublisher>();
        return services.AddSingleton<IClientEventPublisher>(new RecordedDeviceEvents());
    }

    public ValueTask PublishAsync<TEvent>(TEvent @event, ClientEventScope scope, CancellationToken ct = default)
        where TEvent : class, IClientEvent {
        Published.Enqueue(((DeviceChanged)(object)@event, scope));
        return ValueTask.CompletedTask;
    }
}

/// <summary>The event in memory.</summary>
public sealed class InMemoryDeviceChangedTests : DeviceChangedTests, IAsyncDisposable {
    private readonly ServiceProvider _services = RecordedDeviceEvents.Add(DeviceKindsUnderTest.Add(new ServiceCollection()
            .AddLogging()
            .AddSingleton<TimeProvider>(DeviceClock.Create())
            .AddSingleton<ITenantResolver, NoTenantResolver>()
            .AddElarionTenantScoping()
            .AddElarionInMemoryDevices()))
        .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

    protected override Task<IServiceProvider> ServicesAsync() {
        return Task.FromResult<IServiceProvider>(_services);
    }

    public ValueTask DisposeAsync() {
        return _services.DisposeAsync();
    }
}

/// <summary>The event on PostgreSQL, where a change can be part of the caller's unit of work.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlDeviceChangedTests(PostgreSqlDevicesFixture fixture)
    : DeviceChangedTests, IClassFixture<PostgreSqlDevicesFixture>, IAsyncDisposable {
    private StoreTestHost? _host;

    protected override async Task<IServiceProvider> ServicesAsync() {
        _host = await fixture.CreateHostAsync(StoreHost.Sql, static services => RecordedDeviceEvents.Add(services));
        return _host.Services;
    }

    [Fact]
    public async Task WhatWasRolledBack_IsNotTold() {
        await using var page = await StartAsync();
        var kept = (await page.Caller.CreateAsync()).Id;
        var undone = (await page.Caller.CreateAsync()).Id;
        var rolledBack = (await page.Caller.CreateAsync()).Id;
        await page.OfAsync(kept);

        await using (var scope = _host!.CreateScope()) {
            var devices = scope.Get<IDevices>();
            await using var unitOfWork = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            await devices.RenameAsync(kept, "kept", Ct);
            await unitOfWork.CreateSavepointAsync("before", Ct);
            await devices.RenameAsync(undone, "undone", Ct);
            await unitOfWork.RollbackToSavepointAsync("before", Ct);
            await page.FlushAsync();
            page.Events.Published.Should().BeEmpty("nothing is committed yet");
            await unitOfWork.CommitAsync(Ct);
        }

        await using (var scope = _host.CreateScope()) {
            await using var unitOfWork = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            await scope.Get<IDevices>().RetireAsync(rolledBack, Ct);
            await unitOfWork.RollbackAsync(Ct);
        }

        await page.FlushAsync();
        page.Events.Published.Select(static change => change.Event.Id).Should().Equal(kept);
    }

    public async ValueTask DisposeAsync() {
        if (_host is not null) await _host.DisposeAsync();
    }
}
