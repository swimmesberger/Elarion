using System.Reflection;
using AwesomeAssertions;
using Elarion.Abstractions.Connections;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;
using Elarion.ClientCommands;
using Elarion.Devices;
using Elarion.Queues;
using Elarion.Sql;
using Elarion.Tests.ClientCommands;
using Elarion.Tests.Connections.Commands;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Elarion.Tests.Devices.DeviceOpenWorkContractTests;

namespace Elarion.Tests.Devices;

/// <summary>Device commands and client commands beside each other in one host (spec 0144, FR-025 to FR-028).</summary>
[Trait("Category", "Integration")]
public sealed class DeviceCommandLayerTests(PostgreSqlDevicesFixture fixture) : IClassFixture<PostgreSqlDevicesFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Spec0144_FR026_FR028_NeitherSeesOrChangesWhatIsTheOthers(bool devicesOnPostgreSql, bool clientsOnPostgreSql) {
        await using var host = await HostAsync(devicesOnPostgreSql, clientsOnPostgreSql);
        await using var devices = new DeviceCaller(host.Services);
        var device = await devices.ConfiguredAsync();
        // A client with the id of the device.
        await using var clients = new CommandCaller(host.Services, principal: device.Id);
        var toDevice = await devices.SendAsync(device.Id, new OpenValve());
        var toClient = await clients.SendAsync(new UpdateKiosk("4.2"));

        (await clients.Commands.FindAsync(toDevice, Ct)).Should().BeNull();
        (await clients.Commands.CancelAsync(toDevice, Ct)).IsSuccess.Should().BeFalse();
        (await clients.Commands.ListAsync(device.Id, cancellationToken: Ct)).Items.Select(static item => item.Id).Should().Equal(toClient);
        (await clients.ReportAsync(toDevice, ClientCommandState.Succeeded)).Should().BeNull();
        (await devices.Commands.FindAsync(toClient, Ct)).Should().BeNull();
        (await devices.Commands.CancelAsync(toClient, Ct)).IsSuccess.Should().BeFalse();
        (await devices.Commands.ListAsync(device.Id, cancellationToken: Ct)).Items.Select(static item => item.Id)
            .Should().Equal(toDevice);
        await devices.ReportAsync(device.Id, Outcome(toClient, ClientCommandState.Succeeded));

        (await clients.TakeAsync())!.Id.Should().Be(toClient);
        (await devices.TakeAsync(device.Id)).Command!.Id.Should().Be(toDevice);
        await clients.ReportAsync(toDevice, ClientCommandState.Failed, error: "not mine");
        await devices.ReportAsync(device.Id, Outcome(toClient, ClientCommandState.Failed, error: "not mine"));
        (await devices.StateAsync(toDevice)).Should().Be(ClientCommandState.Sent);
        (await clients.StateAsync(toClient)).Should().Be(ClientCommandState.Sent);

        await devices.ReportAsync(device.Id, Outcome(toDevice, ClientCommandState.Succeeded));
        await clients.ReportAsync(toClient, ClientCommandState.Failed, error: "mine");
        (await devices.StateAsync(toDevice)).Should().Be(ClientCommandState.Succeeded);
        (await clients.StateAsync(toClient)).Should().Be(ClientCommandState.Failed);
    }

    [Fact]
    public void Spec0144_FR026_ACommandToADevice_CannotBeSentAsAnotherClients() {
        typeof(IDeviceCommand).Should().NotBeAssignableTo<IClientCommand>();
    }

    [Theory]
    [InlineData(DeviceCommandLayer.QueueName)]
    [InlineData(ClientCommandLayer.QueueName)]
    public async Task Spec0144_FR022_FR025_OneQueueIsPaused_WhileTheOtherGoesOn(string paused) {
        await using var host = await HostAsync(true, true);
        await using var devices = new DeviceCaller(host.Services);
        await using var clients = new CommandCaller(host.Services);
        var device = await devices.ConfiguredAsync();
        await devices.SendAsync(device.Id, new OpenValve());
        await clients.SendAsync(new UpdateKiosk("4.2"));

        await devices.Services.GetRequiredService<IQueueControl>().PauseAsync(paused, "maintenance", Ct);

        var devicesArePaused = paused == DeviceCommandLayer.QueueName;
        ((await devices.TakeAsync(device.Id)).Command is null).Should().Be(devicesArePaused);
        (await clients.TakeAsync() is null).Should().Be(!devicesArePaused);
    }

    // The command the look saw is over, and the next one was committed with a newer configuration after the look.
    [Fact]
    public async Task Spec0144_FR027_ACommandCommittedDuringTheLook_ComesWithTheConfigurationBeforeIt() {
        Func<Task>? afterTheLook = null;
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql, services => {
            services.AddScoped<IQueueStore>(provider => QueueAfterTheLook.Over(
                provider.GetRequiredService<SqlQueueStore>(), () => Interlocked.Exchange(ref afterTheLook, null)));
        });
        await using var caller = new DeviceCaller(host.Services);
        var device = await caller.ConfiguredAsync();
        await caller.ReportAsync(device.Id, new DeviceReport { Configuration = new() { Applied = 1 } });
        var over = await caller.SendAsync(device.Id, new OpenValve(), TimeSpan.FromSeconds(30));
        caller.Time.Advance(TimeSpan.FromMinutes(1));
        Guid next = default;
        afterTheLook = async () => {
            await using var sender = new DeviceCaller(host.Services);
            (await sender.Configurations.ChangedAsync(device.Id, Ct)).IsSuccess.Should().BeTrue();
            next = await sender.SendAsync(device.Id, new OpenValve());
        };

        var open = await caller.TakeAsync(device.Id);

        next.Should().NotBeEmpty("it was sent after the look");
        open.Command!.Id.Should().Be(next);
        open.Configuration!.Version.Should().Be(2);
        (await caller.StateAsync(over)).Should().Be(ClientCommandState.Expired);
    }

    // The look waits at the commands. If it read the versions before them, it would answer the command without the configuration.
    [Fact]
    public async Task Spec0144_FR027_WhatIsCommittedWhileTheLookReadsTheCommands_ComesWithTheConfigurationBeforeIt() {
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql);
        await using var caller = new DeviceCaller(host.Services);
        var device = await caller.ConfiguredAsync();
        await caller.ReportAsync(device.Id, new DeviceReport { Configuration = new() { Applied = 1 } });
        await using var scope = host.CreateScope();
        await using var unitOfWork = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
        await scope.Session.ExecuteAsync($"LOCK TABLE elarion_client_commands IN ACCESS EXCLUSIVE MODE", Ct);

        var look = Task.Run(async () => {
            await using var other = new DeviceCaller(host.Services);
            return await other.TakeAsync(device.Id);
        }, Ct);
        await Eventually(async () => await host.ScalarAsync<long>(
            "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event = 'relation'") > 0);
        (await scope.Get<IDeviceConfigurations>().ChangedAsync(device.Id, Ct)).IsSuccess.Should().BeTrue();
        var command = (await scope.Get<IDeviceCommands>().SendAsync(device.Id, new OpenValve(), cancellationToken: Ct)).Value;
        await unitOfWork.CommitAsync(Ct);

        var open = await look;
        open.Command!.Id.Should().Be(command);
        open.Configuration!.Version.Should().Be(2);
    }

    private Task<StoreTestHost> HostAsync(bool devicesOnPostgreSql, bool clientsOnPostgreSql) {
        return fixture.CreateHostAsync(StoreHost.Sql, services => {
            if (!devicesOnPostgreSql) services.AddElarionInMemoryDevices();
            if (clientsOnPostgreSql) services.AddElarionPostgreSqlClientCommands();
            else services.AddElarionInMemoryClientCommands();
            ClientCommandTestsModuleElarionModuleServices.ConfigureDefaultServices(services);
        });
    }

    /// <summary>Runs something between the look of a ledger and its first question to the queue.</summary>
    public class QueueAfterTheLook : DispatchProxy {
        private IQueueStore _store = null!;
        private Func<Func<Task>?> _once = null!;

        public static IQueueStore Over(IQueueStore store, Func<Func<Task>?> once) {
            var proxy = Create<IQueueStore, QueueAfterTheLook>();
            ((QueueAfterTheLook)(object)proxy)._store = store;
            ((QueueAfterTheLook)(object)proxy)._once = once;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args) {
            // On its own flow: the caller waits in the middle of its transaction.
            if (method!.Name == nameof(IQueueStore.TakeAsync) && _once() is { } between) Task.Run(between).GetAwaiter().GetResult();
            return method.Invoke(_store, args);
        }
    }
}
