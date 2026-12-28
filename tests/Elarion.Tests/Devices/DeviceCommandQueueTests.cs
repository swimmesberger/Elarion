using System.Diagnostics;
using AwesomeAssertions;
using Elarion.Abstractions.Connections;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;
using Elarion.ClientCommands;
using Elarion.Devices;
using Elarion.Queues;
using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.MultiTenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Elarion.Tests.Devices.DeviceOpenWorkContractTests;

namespace Elarion.Tests.Devices;

/// <summary>Device commands as messages of the queue (spec 0142, FR-023 to FR-026).</summary>
[Trait("Category", "Integration")]
public sealed class DeviceCommandQueueTests(PostgreSqlDevicesFixture fixture) : IClassFixture<PostgreSqlDevicesFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Spec0142_FR023_ACommand_IsAMessageWithItsId_UntilTheDeviceReports() {
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql);
        await using var caller = new DeviceCaller(host.Services);
        var device = await caller.ConfiguredAsync();
        var first = await caller.SendAsync(device.Id, new OpenValve());
        var second = await caller.SendAsync(device.Id, new OpenValve());

        var messages = await MessagesAsync(host);
        messages.Select(static message => (message.Id, message.State)).Should().BeEquivalentTo(
            [(first, MessageState.Waiting), (second, MessageState.Blocked)]);
        messages.Should().OnlyContain(message => message.Name == "devices.command" && message.Queue == "devices.command"
                                                 && message.Key == "device:" + device.Id);

        await caller.TakeAsync(device.Id);
        var sent = (await MessagesAsync(host)).Single(message => message.Id == first);
        sent.TakenBy.Should().Be(device.Id);
        sent.TakenUntil.Should().Be((await caller.Commands.FindAsync(first, Ct))!.ExpiresAt + LedgerCommand.Grace);

        await caller.ReportAsync(device.Id, Outcome(first, ClientCommandState.Running));
        (await MessagesAsync(host)).Single(message => message.Id == first).TakenUntil
            .Should().Be(caller.Now + TimeSpan.FromMinutes(10) + LedgerCommand.Grace, "it has the time it may run");

        await caller.ReportAsync(device.Id, Outcome(first, ClientCommandState.Failed, error: "stuck"));
        (await MessagesAsync(host)).Should().ContainSingle("the record keeps the outcome, and no dead message holds the next one back")
            .Which.State.Should().Be(MessageState.Waiting);
    }

    [Fact]
    public async Task Spec0142_FR023_APausedQueue_SendsNothing_UntilItGoesOn() {
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql);
        await using var caller = new DeviceCaller(host.Services);
        var device = await caller.ConfiguredAsync();
        var command = await caller.SendAsync(device.Id, new OpenValve());
        var control = caller.Services.GetRequiredService<IQueueControl>();

        await control.PauseAsync(DeviceCommandLayer.QueueName, "maintenance", Ct);
        (await caller.TakeAsync(device.Id)).Command.Should().BeNull();
        await control.ResumeAsync(DeviceCommandLayer.QueueName, Ct);

        (await caller.TakeAsync(device.Id)).Command!.Id.Should().Be(command);
    }

    // The queue's own operations are for operators, and see every message.
    [Fact]
    public async Task Spec0142_FR023_AMessageAnOperatorTakesOut_CancelsItsCommand() {
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql, static services => PublishedEvents.Add(services));
        await using var caller = new DeviceCaller(host.Services);
        var device = await caller.ConfiguredAsync();
        var command = await caller.SendAsync(device.Id, new OpenValve());

        (await caller.Services.GetRequiredService<IQueueStore>().CancelAsync(command, Ct)).Should().Be(MessageChange.Made);

        (await caller.StateAsync(command)).Should().Be(ClientCommandState.Cancelled);
        host.Services.GetRequiredService<PublishedEvents>().All.Select(static item => item.Event).OfType<DeviceCommandEnded>()
            .Should().ContainSingle().Which.State.Should().Be(ClientCommandState.Cancelled);
    }

    // The answer reached the device, and what noted that it was sent did not commit.
    [Theory]
    [InlineData(ClientCommandState.Running)]
    [InlineData(ClientCommandState.Succeeded)]
    [InlineData(ClientCommandState.Failed)]
    public async Task Spec0142_FR024_WhatADeviceReportsOfACommandWhoseSendWasRolledBack_Counts(ClientCommandState reported) {
        var host = await fixture.GetHostAsync(StoreHost.Sql);
        await using var caller = new DeviceCaller(host.Services);
        var device = await caller.ConfiguredAsync();
        var command = await caller.SendAsync(device.Id, new OpenValve());
        var next = await caller.SendAsync(device.Id, new OpenValve());
        await using (var scope = host.CreateScope()) {
            await using var unitOfWork = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            (await scope.Get<IDevices>().TakeOpenWorkAsync(device.Id, cancellationToken: Ct)).Value.Command!.Id.Should().Be(command);
            await unitOfWork.RollbackAsync(Ct);
        }

        (await caller.StateAsync(command)).Should().Be(ClientCommandState.Waiting);
        await caller.ReportAsync(device.Id, Outcome(command, reported, error: reported == ClientCommandState.Failed ? "stuck" : null));

        (await caller.StateAsync(command)).Should().Be(reported);
        if (reported != ClientCommandState.Running) (await caller.TakeAsync(device.Id)).Command!.Id.Should().Be(next);
        else (await caller.Commands.FindAsync(command, Ct))!.SentAt.Should().Be(caller.Now);
    }

    [Fact]
    public async Task Spec0142_FR026_ASendToADevice_WaitsForTheOneBefore_AndNotForThoseToOthers() {
        var host = await fixture.GetHostAsync(StoreHost.Sql);
        await using var caller = new DeviceCaller(host.Services);
        var device = await caller.ConfiguredAsync();
        var other = await caller.ConfiguredAsync();
        await using var scope = host.CreateScope();
        await using var unitOfWork = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
        var first = (await scope.Get<IDeviceCommands>().SendAsync(device.Id, new OpenValve(), cancellationToken: Ct)).Value;

        await caller.SendAsync(other.Id, new OpenValve());
        var second = Task.Run(async () => {
            await using var later = new DeviceCaller(host.Services);
            return await later.SendAsync(device.Id, new OpenValve());
        }, Ct);
        await Eventually(async () => await host.ScalarAsync<long>(
            "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event = 'advisory'") > 0);
        second.IsCompleted.Should().BeFalse();
        await unitOfWork.CommitAsync(Ct);

        var sent = await second;
        (await caller.TakeAsync(device.Id)).Command!.Id.Should().Be(first);
        await caller.ReportAsync(device.Id, Outcome(first, ClientCommandState.Succeeded));
        (await caller.TakeAsync(device.Id)).Command!.Id.Should().Be(sent);
    }

    [Fact]
    public async Task Spec0142_FR026_OneUnitOfWork_SendsToFiveThousandDevices() {
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql);
        await using var caller = new DeviceCaller(host.Services);
        var device = await caller.ConfiguredAsync();
        await using var scope = host.CreateScope();
        await scope.Session.ExecuteAsync(
            $"""
             INSERT INTO elarion_devices (device_id, kind, kind_assigned, name, state, created_at, credential_generation, paired_at)
             SELECT 'fleet-' || n, kind, kind_assigned, name, state, created_at, credential_generation, paired_at
             FROM elarion_devices, generate_series(1, 5000) n WHERE device_id = {device.Id}
             """, Ct);

        await using (var unitOfWork = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct)) {
            for (var index = 1; index <= 5000; index++)
                (await scope.Get<IDeviceCommands>().SendAsync($"fleet-{index}", new OpenValve(), cancellationToken: Ct))
                    .IsSuccess.Should().BeTrue();
            await unitOfWork.CommitAsync(Ct);
        }

        (await host.ScalarAsync<long>(
                "SELECT count(*) FROM elarion_client_commands c JOIN elarion_queue_messages m ON m.id = c.id AND m.state = 'waiting'"))
            .Should().Be(5000);
    }

    [Fact]
    public async Task Spec0142_FR024_ACommandSentInTheSystemScope_ReachesTheDevice_AndEndsInItsTenant() {
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql, static services => PublishedEvents.Add(services));
        await using var acme = new DeviceCaller(host.Services, "acme");
        await using var system = new DeviceCaller(host.Services);
        var device = await acme.ConfiguredAsync();

        Guid command;
        using (system.Services.GetRequiredService<ITenantContext>().SystemScope()) command = await system.SendAsync(device.Id, new OpenValve());

        (await acme.TakeAsync(device.Id)).Command!.Id.Should().Be(command);
        await acme.ReportAsync(device.Id, Outcome(command, ClientCommandState.Succeeded));
        host.Services.GetRequiredService<PublishedEvents>().All.Where(static item => item.Event is DeviceCommandEnded)
            .Should().ContainSingle().Which.Tenant.Should().Be("acme");
    }

    // ADR-0294. With "acme" the operator's own tenant is the device's, which is no reason to stay in the system scope.
    [Theory]
    [InlineData(null)]
    [InlineData("acme")]
    public async Task Spec0142_FR024_ACommandCancelledInTheSystemScope_EndsInItsTenant(string? operators) {
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql, static services => PublishedEvents.Add(services));
        await using var acme = new DeviceCaller(host.Services, "acme");
        await using var system = new DeviceCaller(host.Services, operators);
        var device = await acme.ConfiguredAsync();
        var command = await acme.SendAsync(device.Id, new OpenValve());

        using (system.Services.GetRequiredService<ITenantContext>().SystemScope())
            (await system.Commands.CancelAsync(command, Ct)).IsSuccess.Should().BeTrue();

        host.Services.GetRequiredService<PublishedEvents>().All.Where(static item => item.Event is DeviceCommandEnded)
            .Should().ContainSingle().Which.Tenant.Should().Be("acme");
    }

    // ADR-0294. What the caller has not saved yet is the caller's work: it is written before the call enters the
    // command's tenant, not stamped with that tenant or refused there.
    [Fact]
    public async Task Spec0142_FR024_ACommandCancelledInTheSystemScope_LeavesTheCallersUnsavedRowsInTheirTenant() {
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql, static services => {
            services.AddElarionDbContext<TenantDbContext>(static (options, connection) => options.UseNpgsql(connection));
            services.AddElarionTenantScopingEntityFrameworkCore<TenantDbContext>();
        });
        await using (var setup = host.CreateScope())
            await setup.Session.ExecuteAsync($"CREATE TABLE notes (\"Id\" uuid PRIMARY KEY, tenant_id uuid NOT NULL, name text NOT NULL)", Ct);
        await using var acme = new DeviceCaller(host.Services, "acme");
        var device = await acme.ConfiguredAsync();
        var command = await acme.SendAsync(device.Id, new OpenValve());
        var globex = Guid.CreateVersion7();

        await using var scope = host.CreateScope();
        using (scope.Get<ITenantContext>().SystemScope()) {
            await using var unitOfWork = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            scope.Get<TenantDbContext>().Notes.Add(new Note { Name = "unsaved", TenantId = globex });
            (await scope.Get<IDeviceCommands>().CancelAsync(command, Ct)).IsSuccess.Should().BeTrue();
            await unitOfWork.CommitAsync(Ct);
        }

        (await host.ScalarAsync<Guid>("SELECT tenant_id FROM notes")).Should().Be(globex);
    }

    // The page says so: without a unit of work, save before the call. Another tenant's row is refused, and nothing is done.
    [Fact]
    public async Task Spec0142_FR024_ACommandCancelledInTheSystemScope_WithoutAUnitOfWork_RefusesTheUnsavedRowOfAnotherTenant() {
        var owner = Guid.CreateVersion7().ToString();
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql, static services => {
            services.AddElarionDbContext<TenantDbContext>(static (options, connection) => options.UseNpgsql(connection));
            services.AddElarionTenantScopingEntityFrameworkCore<TenantDbContext>();
        });
        await using var acme = new DeviceCaller(host.Services, owner);
        var device = await acme.ConfiguredAsync();
        var command = await acme.SendAsync(device.Id, new OpenValve());

        await using var scope = host.CreateScope();
        using (scope.Get<ITenantContext>().SystemScope()) {
            scope.Get<TenantDbContext>().Notes.Add(new Note { Name = "unsaved", TenantId = Guid.CreateVersion7() });
            var cancel = async () => await scope.Get<IDeviceCommands>().CancelAsync(command, Ct);
            await cancel.Should().ThrowAsync<TenantScopeViolationException>();
        }

        (await acme.StateAsync(command)).Should().Be(ClientCommandState.Waiting);
    }

    [Fact]
    public async Task Spec0142_FR024_ACancel_AndASendThatReplacesTheSame_DoNotDeadlock() {
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql);
        await using var caller = new DeviceCaller(host.Services);
        var device = await caller.ConfiguredAsync();
        var waiting = await caller.SendAsync(device.Id, new Blink());
        await using var scope = host.CreateScope();
        await using var unitOfWork = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
        (await scope.Get<IDeviceCommands>().SendAsync(device.Id, new OpenValve(), cancellationToken: Ct)).IsSuccess.Should().BeTrue();
        var cancel = Task.Run(async () => await caller.Commands.CancelAsync(waiting, Ct), Ct);
        await Eventually(async () => await host.ScalarAsync<long>(
            "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event = 'advisory'") > 0);

        var newest = (await scope.Get<IDeviceCommands>().SendAsync(device.Id, new Blink(), cancellationToken: Ct)).Value;
        await unitOfWork.CommitAsync(Ct);

        (await cancel).IsSuccess.Should().BeFalse("the send took it out before");
        (await caller.StateAsync(waiting)).Should().Be(ClientCommandState.Cancelled);
        (await caller.StateAsync(newest)).Should().Be(ClientCommandState.Waiting);
    }

    // The queue finds such a command a moment after its commit, and nothing tells the link.
    [Fact]
    public async Task Spec0142_FR024_ACommandSentAboveReadCommitted_ReachesALinkedDevice_BeforeTheNextRound() {
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql);
        await using var caller = new DeviceCaller(host.Services);
        var device = await caller.ConfiguredAsync();
        await using var node = await LinkNode.StartAsync(host.Services);
        var target = new RecordingTarget();
        await using var link = await node.Links.OpenAsync(IdentityOf(device), target, Ct);
        link.Start(null);
        await Eventually(() => target.Versions.SequenceEqual([1]));

        Guid command;
        await using (var scope = host.CreateScope()) {
            await using var unitOfWork = await scope.UnitOfWork.BeginAsync(
                new UnitOfWorkOptions { IsolationLevel = System.Data.IsolationLevel.RepeatableRead }, Ct);
            command = (await scope.Get<IDeviceCommands>().SendAsync(device.Id, new OpenValve(), cancellationToken: Ct)).Value;
            await unitOfWork.CommitAsync(Ct);
        }

        var worker = host.Services.GetRequiredService<QueueWorker>();
        await worker.StartAsync(Ct);
        try {
            await Eventually(async () => (await MessagesAsync(host)).Single().State != MessageState.Blocked);
            for (var second = 0; second < 5 && target.Commands.Count == 0; second++) {
                caller.Time.Advance(TimeSpan.FromSeconds(1));
                await Task.Delay(200, Ct);
            }
        }
        finally {
            await worker.StopAsync(CancellationToken.None);
        }

        target.Commands.Should().Equal(command);
    }

    // A host that never opened a link: the queue's worker, on the clock, ends what nobody asks for.
    [Fact]
    public async Task Spec0142_FR023_TheQueuesWorker_EndsAnOverdueCommand_WithoutALink() {
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql);
        await using var caller = new DeviceCaller(host.Services);
        var device = await caller.ConfiguredAsync();
        var command = await caller.SendAsync(device.Id, new OpenValve(), TimeSpan.FromSeconds(30));
        caller.Time.Advance(TimeSpan.FromSeconds(30));
        var worker = host.Services.GetRequiredService<QueueWorker>();

        var started = Stopwatch.StartNew();
        await worker.StartAsync(Ct);
        try {
            await Eventually(async () => await caller.StateAsync(command) == ClientCommandState.Expired);
        }
        finally {
            await worker.StopAsync(CancellationToken.None);
        }

        started.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(30));
    }

    private static async Task<IReadOnlyList<MessageInfo>> MessagesAsync(StoreTestHost host) {
        await using var scope = host.CreateScope();
        return await scope.Get<IQueueStore>().ListAsync(new MessageFilter { Names = [DeviceCommandLayer.QueueName] }, Ct);
    }
}
