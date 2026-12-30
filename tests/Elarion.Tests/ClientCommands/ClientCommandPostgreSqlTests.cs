using System.Data;
using System.Text.Json;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Connections;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;
using Elarion.ClientCommands;
using Elarion.Migrations;
using Elarion.Queues;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Elarion.Sql.Tenancy;
using Elarion.Tests.Connections.Commands;
using Elarion.Tests.Devices;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Jobs;
using Elarion.Tests.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Xunit;
using static Elarion.Tests.Devices.DeviceOpenWorkContractTests;

namespace Elarion.Tests.ClientCommands;

/// <summary>What spec 0144 says of units of work, events, several nodes and the database.</summary>
[Trait("Category", "Integration")]
public sealed class ClientCommandPostgreSqlTests(PostgreSqlClientCommandsFixture fixture) : IClassFixture<PostgreSqlClientCommandsFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(StoreHost.Sql)]
    [InlineData(StoreHost.EntityFrameworkCore)]
    public async Task FR003_ACommand_IsInTheCallersUnitOfWork(StoreHost kind) {
        await using var node = await CommandNode.StartAsync(await fixture.CreateHostAsync(kind));
        await using var caller = new CommandCaller(node.Host.Services);
        await using var watch = new Watch(caller);

        await using (var scope = node.Host.CreateScope()) {
            await using var unitOfWork = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            await scope.WriteBusinessRowAsync("rolled back", Ct);
            await SendAsync(scope, caller);
            await unitOfWork.RollbackAsync(Ct);
        }

        Guid command;
        await using (var scope = node.Host.CreateScope()) {
            await using var unitOfWork = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            await scope.WriteBusinessRowAsync("committed", Ct);
            command = await SendAsync(scope, caller);
            (await caller.Commands.FindAsync(command, Ct)).Should().BeNull();
            await unitOfWork.CommitAsync(Ct);
        }

        await watch.HasAsync(command);
        (await caller.Commands.ListAsync(caller.Principal, cancellationToken: Ct)).Items.Should().ContainSingle();
        (await node.Host.CountBusinessRowsAsync("committed")).Should().Be(1);
    }

    [Fact]
    public async Task FR009_FR014_TheEnd_IsPublishedOnce_InTheTenantOfTheCommand() {
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql, static services => PublishedEvents.Add(services));
        await using var none = new CommandCaller(host.Services);
        await using var acme = new CommandCaller(host.Services, "acme", none.Principal);
        var published = host.Services.GetRequiredService<PublishedEvents>();
        var command = (await none.Commands.SendAsync(none.Principal, new UpdateKiosk("4.2"),
            new ClientCommandOptions { TenantId = "acme" }, Ct)).Value;
        await acme.TakeAsync();
        await acme.ReportAsync(command, ClientCommandState.Running);
        published.All.Should().BeEmpty();

        await acme.ReportAsync(command, ClientCommandState.Succeeded, """{"from":"4.1","to":"4.2"}""");
        await acme.ReportAsync(command, ClientCommandState.Succeeded);

        var (tenant, @event) = published.All.Should().ContainSingle().Which;
        tenant.Should().Be("acme");
        var ended = @event.Should().BeOfType<ClientCommandEnded>().Which;
        (ended.CommandId, ended.PrincipalId, ended.Name, ended.State, ended.Error, ended.EndedAt).Should().Be(
            (command, none.Principal, "kiosk.update", ClientCommandState.Succeeded, null, none.Now));
        ended.Result!.Value.GetProperty("to").GetString().Should().Be("4.2");

        await none.Commands.SendAsync(none.Principal, new ShowMessage("a"), new ClientCommandOptions { TenantId = "acme" }, Ct);
        await none.Commands.SendAsync(none.Principal, new ShowMessage("b"), new ClientCommandOptions { TenantId = "acme" }, Ct);
        none.Time.Advance(TimeSpan.FromMinutes(1));
        await host.Services.GetRequiredService<QueueWorker>().EndOverAsync();

        published.All.Skip(1).Select(static item => (item.Tenant, ((ClientCommandEnded)item.Event).State))
            .Should().Equal(("acme", ClientCommandState.Cancelled), ("acme", ClientCommandState.Expired));
    }

    [Fact]
    public async Task FR013_FR014_WorkInTheSystemScope_ThatEndsACommand_PublishesInTheTenantOfTheCommand() {
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql, static services => PublishedEvents.Add(services));
        await using var caller = new CommandCaller(host.Services);
        using var system = caller.Services.GetRequiredService<ITenantContext>().SystemScope();
        var acme = new ClientCommandOptions { TenantId = "acme" };
        await caller.Commands.SendAsync(caller.Principal, new ShowMessage("a"), acme, Ct);
        var command = (await caller.Commands.SendAsync(caller.Principal, new ShowMessage("b"), acme, Ct)).Value;

        (await caller.Commands.CancelAsync(command, Ct)).IsSuccess.Should().BeTrue();

        host.Services.GetRequiredService<PublishedEvents>().All.Select(static published => published.Tenant).Should().Equal("acme", "acme");
    }

    [Fact]
    public async Task FR009_AnEndWhoseEventCannotBePublished_IsNotNoted() {
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql, static services => PublishedEvents.Add(services));
        await using var caller = new CommandCaller(host.Services);
        var command = await caller.SendAsync(new UpdateKiosk("4.2"));
        await caller.TakeAsync();
        host.Services.GetRequiredService<PublishedEvents>().Failing = true;

        var report = async () => await caller.ReportAsync(command, ClientCommandState.Succeeded);
        await report.Should().ThrowAsync<InvalidOperationException>();
        host.Services.GetRequiredService<PublishedEvents>().Failing = false;

        await using var later = new CommandCaller(host.Services, null, caller.Principal);
        (await later.StateAsync(command)).Should().Be(ClientCommandState.Sent);
        (await later.ReportAsync(command, ClientCommandState.Succeeded)).Should().NotBeNull();
    }

    // The client answered already, and what noted that it was sent did not commit.
    [Theory]
    [InlineData(ClientCommandState.Running)]
    [InlineData(ClientCommandState.Succeeded)]
    [InlineData(ClientCommandState.Failed)]
    public async Task FR019_WhatAClientReportsOfACommandWhoseTakeWasRolledBack_Counts(ClientCommandState reported) {
        var host = await fixture.GetHostAsync(StoreHost.Sql);
        await using var caller = new CommandCaller(host.Services);
        var command = await caller.SendAsync(new UpdateKiosk("4.2"));
        await using (var scope = host.CreateScope()) {
            await using var unitOfWork = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            (await scope.Get<IClientCommandInbox>().TakeAsync(caller.Principal, Ct))!.Id.Should().Be(command);
            await unitOfWork.RollbackAsync(Ct);
        }

        (await caller.StateAsync(command)).Should().Be(ClientCommandState.Waiting);
        (await caller.ReportAsync(command, reported))!.State.Should().Be(reported);
        (await caller.StateAsync(command)).Should().Be(reported);
    }

    // An operation of a client that only asks: how the last one ended and the next one, in one unit of work.
    [Fact]
    public async Task FR019_AReportAndTheNextCommand_AreOneUnitOfWork() {
        var host = await fixture.GetHostAsync(StoreHost.Sql);
        await using var caller = new CommandCaller(host.Services);
        var first = await caller.SendAsync(new UpdateKiosk("4.2"));
        var second = await caller.SendAsync(new UpdateKiosk("4.3"));
        await caller.TakeAsync();

        await using (var scope = host.CreateScope()) {
            await using var unitOfWork = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            var inbox = scope.Get<IClientCommandInbox>();
            (await inbox.ReportAsync(caller.Principal, new ClientCommandReport { Id = first, State = ClientCommandState.Succeeded }, Ct))
                .Value.Should().NotBeNull();
            (await inbox.TakeAsync(caller.Principal, Ct))!.Id.Should().Be(second);
            await unitOfWork.CommitAsync(Ct);
        }

        (await caller.StateAsync(first)).Should().Be(ClientCommandState.Succeeded);
        (await caller.StateAsync(second)).Should().Be(ClientCommandState.Sent);
    }

    [Fact]
    public async Task FR006_ASend_WaitsForTheOneBeforeToThePrincipal_AndNotForThoseToOthers() {
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql);
        await using var caller = new CommandCaller(host.Services);
        await using var sameIdElsewhere = new CommandCaller(host.Services, "acme", caller.Principal);
        await using var scope = host.CreateScope();
        await using var unitOfWork = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
        var first = await SendAsync(scope, caller);

        await sameIdElsewhere.SendAsync(new UpdateKiosk("4.2"));
        var second = Task.Run(async () => {
            await using var later = new CommandCaller(host.Services, null, caller.Principal);
            return await later.SendAsync(new UpdateKiosk("4.3"));
        }, Ct);
        await WaitsForALockAsync(host);
        second.IsCompleted.Should().BeFalse();
        await unitOfWork.CommitAsync(Ct);

        var sent = await second;
        (await caller.TakeAsync())!.Id.Should().Be(first);
        await caller.ReportAsync(first, ClientCommandState.Succeeded);
        (await caller.TakeAsync())!.Id.Should().Be(sent);
    }

    // Both take the lock of the principal before the row of the command.
    [Fact]
    public async Task FR007_ACancel_AndASendThatReplacesTheSame_DoNotDeadlock() {
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql);
        await using var caller = new CommandCaller(host.Services);
        var waiting = await caller.SendAsync(new ShowMessage("a"));
        await using var scope = host.CreateScope();
        await using var unitOfWork = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
        await SendAsync(scope, caller);
        var cancel = Task.Run(async () => await caller.Commands.CancelAsync(waiting, Ct), Ct);
        await WaitsForALockAsync(host);

        var newest = (await scope.Get<IClientCommands>().SendAsync(caller.Principal, new ShowMessage("b"), cancellationToken: Ct)).Value;
        await unitOfWork.CommitAsync(Ct);

        (await cancel).IsSuccess.Should().BeFalse("the send took it out before");
        (await caller.StateAsync(waiting)).Should().Be(ClientCommandState.Cancelled);
        (await caller.StateAsync(newest)).Should().Be(ClientCommandState.Waiting);
    }

    [Fact]
    public async Task FR007_ACancel_WhileTheCommandIsTaken_ComesTooLate() {
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql);
        await using var caller = new CommandCaller(host.Services);
        var command = await caller.SendAsync(new UpdateKiosk("4.2"));
        await using var scope = host.CreateScope();
        await using var unitOfWork = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
        (await scope.Get<IClientCommandInbox>().TakeAsync(caller.Principal, Ct))!.Id.Should().Be(command);
        var cancel = Task.Run(async () => await caller.Commands.CancelAsync(command, Ct), Ct);
        await WaitsForALockAsync(host);

        await unitOfWork.CommitAsync(Ct);

        (await cancel).Error.Code.Should().Be(ClientCommandErrorCodes.CommandSent);
        (await caller.StateAsync(command)).Should().Be(ClientCommandState.Sent);
    }

    [Fact]
    public async Task FR005_FR009_ReportsAndTheExpiryAtTheSameMoment_EndACommandOnce() {
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql, static services => PublishedEvents.Add(services));
        await using var caller = new CommandCaller(host.Services);
        var published = host.Services.GetRequiredService<PublishedEvents>();
        for (var round = 1; round <= 10; round++) {
            var command = await caller.SendAsync(new UpdateKiosk("4.2"));
            await caller.TakeAsync();
            caller.Time.Advance(TimeSpan.FromMinutes(2) + LedgerCommand.Grace);

            var reports = Enumerable.Range(0, 4).Select(_ => Task.Run(async () => {
                await using var other = new CommandCaller(host.Services, null, caller.Principal);
                return await other.ReportAsync(command, ClientCommandState.Succeeded);
            }, Ct)).ToArray();
            await Task.WhenAll([.. reports, Task.Run(() => host.Services.GetRequiredService<QueueWorker>().EndOverAsync(), Ct)]);
            await host.Services.GetRequiredService<QueueWorker>().EndOverAsync();

            var state = await caller.StateAsync(command);
            state.Should().BeOneOf(ClientCommandState.Succeeded, ClientCommandState.Expired);
            reports.Count(static report => report.Result is not null).Should().Be(state == ClientCommandState.Succeeded ? 1 : 0);
            published.All.Should().HaveCount(round);
            ((ClientCommandEnded)published.All[^1].Event).State.Should().Be(state);
        }
    }

    [Fact]
    public async Task FR015_WhoeverTakesAtTheSameMoment_GetsTheSameCommand() {
        var host = await fixture.GetHostAsync(StoreHost.Sql);
        await using var caller = new CommandCaller(host.Services);
        var command = await caller.SendAsync(new UpdateKiosk("4.2"));
        await caller.SendAsync(new UpdateKiosk("4.3"));

        var taken = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(async () => {
            await using var other = new CommandCaller(host.Services, null, caller.Principal);
            return (await other.TakeAsync())?.Id;
        }, Ct)));

        taken.Should().OnlyContain(id => id == command);
    }

    [Fact]
    public async Task FR016_ACommandSentOnAnotherNode_ReachesTheWatcher() {
        await using var here = await CommandNode.StartAsync(await fixture.CreateHostAsync(StoreHost.Sql));
        await using var there = fixture.CreatePeer(here.Host, WithClockOf(here.Host));
        await using var caller = new CommandCaller(here.Host.Services);
        await using var sender = new CommandCaller(there.Services, null, caller.Principal);
        await using var watch = new Watch(caller);

        var first = await sender.SendAsync(new UpdateKiosk("4.2"));
        await watch.HasAsync(first);
        var second = await sender.SendAsync(new UpdateKiosk("4.3"));
        await sender.ReportAsync(first, ClientCommandState.Succeeded);

        await watch.HasAsync(first, second);
    }

    // The hint is there before the command is due here, and no other one comes.
    [Fact]
    public async Task FR016_ACommandOfANodeWhoseClockIsAhead_IsAnsweredOnceItIsDue_AndNotInTheNextRound() {
        await using var here = await CommandNode.StartAsync(await fixture.CreateHostAsync(StoreHost.Sql));
        await using var caller = new CommandCaller(here.Host.Services);
        await using var ahead = fixture.CreatePeer(here.Host,
            services => services.AddSingleton<TimeProvider>(new FakeTimeProvider(caller.Now + TimeSpan.FromSeconds(3))));
        await using var sender = new CommandCaller(ahead.Services, null, caller.Principal);
        await using var watch = new Watch(caller);
        var command = await sender.SendAsync(new UpdateKiosk("4.2"));
        await Task.Delay(300, Ct);
        watch.Commands.Should().BeEmpty();

        caller.Time.Advance(TimeSpan.FromSeconds(3));

        await watch.HasAsync(command);
    }

    [Fact]
    public async Task FR016_ACommandWhoseHintWasLost_IsFoundInTheNextRound() {
        // No round before the node starts: one that is still running would find the second command.
        await using var node = new CommandNode(
            await fixture.CreateHostAsync(StoreHost.Sql, static services => services.ReplaceNodeHints(new LostHints())), true);
        await using var caller = new CommandCaller(node.Host.Services);
        var first = await caller.SendAsync(new UpdateKiosk("4.2"));
        await using var watch = new Watch(caller);
        await watch.HasAsync(first);
        var command = await caller.SendAsync(new UpdateKiosk("4.3"));
        await caller.ReportAsync(first, ClientCommandState.Succeeded);
        await Task.Delay(300, Ct);
        watch.Commands.Should().Equal(first);

        await node.Watches.StartAsync(Ct);

        await watch.HasAsync(first, command);
        var third = await caller.SendAsync(new UpdateKiosk("4.4"));
        await caller.ReportAsync(command, ClientCommandState.Succeeded);

        caller.Time.Advance(ClientCommandWatches.Interval);

        await watch.HasAsync(first, command, third);
    }

    // ADR-0322: the round of the only node is long, so what waits behind a paused queue is looked for by its watcher.
    [Fact]
    public async Task OnTheOnlyNode_ACommandBehindAPausedQueue_ComesSoonAfterThatGoesOn() {
        await using var node = await CommandNode.StartAsync(await fixture.CreateHostAsync(StoreHost.Sql,
            static services => services.AddElarionNodeHints(static options => options.SeveralNodes = false)));
        await using var caller = new CommandCaller(node.Host.Services);
        var control = caller.Services.GetRequiredService<IQueueControl>();
        await using var watch = new Watch(caller);
        await control.PauseAsync("clients.command", "maintenance", Ct);
        var command = await caller.SendAsync(new UpdateKiosk("4.2"));
        await Task.Delay(300, Ct);
        watch.Commands.Should().BeEmpty();
        await control.ResumeAsync("clients.command", Ct);
        var resumedAt = caller.Now;

        await Eventually(() => {
            caller.Time.Advance(TimeSpan.FromSeconds(1));
            return watch.Commands.Count > 0;
        });

        watch.Commands.Should().Equal(command);
        (caller.Now - resumedAt).Should().BeLessThan(ClientCommandWatches.OnlyNodeInterval / 2);
    }

    // The queue finds such a command a moment after its commit, and nothing tells the watcher.
    [Fact]
    public async Task FR016_ACommandSentAboveReadCommitted_IsAnsweredBeforeTheNextRound() {
        await using var node = await CommandNode.StartAsync(await fixture.CreateHostAsync(StoreHost.Sql));
        await using var caller = new CommandCaller(node.Host.Services);
        await using var watch = new Watch(caller);
        var sentAt = caller.Now;
        Guid command;
        await using (var scope = node.Host.CreateScope()) {
            await using var unitOfWork = await scope.UnitOfWork.BeginAsync(
                new UnitOfWorkOptions { IsolationLevel = IsolationLevel.RepeatableRead }, Ct);
            command = await SendAsync(scope, caller);
            await unitOfWork.CommitAsync(Ct);
        }

        // The queue's worker does this once a second.
        await using (var scope = node.Host.CreateScope()) {
            var session = scope.Get<ISqlSession>();
            var dialect = await scope.Get<QueueDatabase>().DialectAsync(session, Ct);
            (await MessageOrder.FreeBlockedAsync(session, dialect, QueueTables.Default, Ct)).Should().Be(1);
        }

        await Eventually(() => {
            caller.Time.Advance(TimeSpan.FromSeconds(1));
            return watch.Commands.Count > 0;
        });

        watch.Commands.Should().Equal(command);
        (caller.Now - sentAt).Should().BeLessThan(ClientCommandWatches.Interval);
    }

    [Fact]
    public async Task FR017_ADatabaseThatFails_IsLogged_AndAskedAgain() {
        using var logs = new CollectedLogs("Elarion.ClientCommands");
        await using var node = await CommandNode.StartAsync(
            await fixture.CreateHostAsync(StoreHost.Sql, services => services.AddSingleton<ILoggerProvider>(logs)));
        await using var caller = new CommandCaller(node.Host.Services);
        var command = await caller.SendAsync(new UpdateKiosk("4.2"));
        await ExecuteAsync(node.Host, "ALTER TABLE elarion_client_commands RENAME TO away");
        await using var watch = new Watch(caller);
        await Eventually(() => logs.Of(LogLevel.Warning).Any(line => line.Contains(caller.Principal, StringComparison.Ordinal)));
        watch.Commands.Should().BeEmpty();

        await ExecuteAsync(node.Host, "ALTER TABLE away RENAME TO elarion_client_commands");
        await Eventually(() => {
            caller.Time.Advance(TimeSpan.FromSeconds(1));
            return watch.Commands.Count > 0;
        });

        watch.Commands.Should().Equal(command);
        watch.Ended.Should().BeNull();
    }

    [Fact]
    public async Task FR017_WatchersHoldNoConnection() {
        var host = await fixture.CreateHostAsync(StoreHost.Sql);
        await using var _ = host;
        await using var node = await CommandNode.StartAsync(fixture.CreatePeer(host, WithClockOf(host), poolSize: 3));
        var callers = Enumerable.Range(0, 20).Select(_ => new CommandCaller(node.Host.Services)).ToArray();
        var watches = callers.Select(static caller => new Watch(caller)).ToArray();

        foreach (var (caller, watch) in callers.Zip(watches)) {
            // On the other host: a scope of this one would keep a connection.
            await using var sender = new CommandCaller(host.Services, null, caller.Principal);
            await watch.HasAsync(await sender.SendAsync(new UpdateKiosk("4.2")));
        }

        foreach (var watch in watches) await watch.DisposeAsync();
        foreach (var caller in callers) await caller.DisposeAsync();
    }

    [Fact]
    public async Task FR017_ANodeOnWhichNobodyWatches_SendsNoStatement() {
        var host = await fixture.CreateHostAsync(StoreHost.Sql);
        await using var _ = host;
        await using var forwarder = new CountingForwarder(host.ConnectionString);
        await using var node = await CommandNode.StartAsync(fixture.CreatePeer(host, through: forwarder));
        await using (var caller = new CommandCaller(host.Services)) await caller.SendAsync(new UpdateKiosk("4.2"));
        // The first round deletes what is old, as one does each hour.
        await Eventually(() => forwarder.Received > 0);
        await node.Watches.RunOnceAsync(Ct);
        await Task.Delay(200, Ct);
        var received = forwarder.Received;

        for (var round = 0; round < 5; round++) await node.Watches.RunOnceAsync(Ct);
        await Task.Delay(200, Ct);

        forwarder.Received.Should().Be(received);
    }

    [Fact]
    public async Task FR010_CommandsThatEndedLongAgo_AreDeleted() {
        await using var node = await CommandNode.StartAsync(await fixture.CreateHostAsync(StoreHost.Sql,
            static services => services.AddElarionPostgreSqlClientCommands(static options => options.Retention = TimeSpan.FromDays(7))));
        await using var caller = new CommandCaller(node.Host.Services);
        var old = await caller.SendAsync(new ShowMessage("a"));
        await caller.Commands.CancelAsync(old, Ct);
        caller.Time.Advance(TimeSpan.FromDays(5));
        var recent = await caller.SendAsync(new ShowMessage("a"));
        await caller.Commands.CancelAsync(recent, Ct);
        var open = await caller.SendAsync(new ShowMessage("a"), TimeSpan.FromDays(30));
        caller.Time.Advance(TimeSpan.FromDays(3));

        await Eventually(async () => await caller.Commands.FindAsync(old, Ct) is null);

        (await caller.Commands.FindAsync(recent, Ct)).Should().NotBeNull();
        (await caller.Commands.FindAsync(open, Ct)).Should().NotBeNull();
    }

    [Fact]
    public async Task FR011_AMetricSaysHowACommandEnded_AndNothingSaysWhatWasInIt() {
        const string secret = "marker-5f1c";
        using var logs = new CollectedLogs("");
        using var meter = new MeterCollector(ClientCommandTelemetry.MeterName);
        using var activities = new ActivityCollector("Elarion.ClientCommands", "Elarion.Queues", "Elarion.Sql", "Npgsql");
        await using var node = await CommandNode.StartAsync(await fixture.CreateHostAsync(StoreHost.Sql,
            services => services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(logs))));
        await using var caller = new CommandCaller(node.Host.Services);
        var command = await caller.SendAsync(new UpdateKiosk(secret));
        await caller.TakeAsync();
        caller.Time.Advance(TimeSpan.FromSeconds(77));

        await using (var scope = node.Host.CreateScope()) {
            await using var unitOfWork = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            await scope.Get<IClientCommandInbox>().ReportAsync(caller.Principal,
                new ClientCommandReport { Id = command, State = ClientCommandState.Failed }, Ct);
            await unitOfWork.RollbackAsync(Ct);
        }

        await caller.ReportAsync(command, ClientCommandState.Succeeded, $$"""{"from":"{{secret}}","to":"4.2"}""");

        // Other tests measure too; 77 seconds is this one's.
        meter.Measurements.Where(static measured => measured is { InstrumentName: "client_command.duration", Value: 77d })
            .Should().ContainSingle("what was rolled back did not end").Which.Tags.Should().BeEquivalentTo(
                new Dictionary<string, object?> {
                    ["elarion.client_command.name"] = "kiosk.update", ["elarion.client_command.outcome"] = "succeeded"
                });
        logs.All.Should().NotContain(static line => line.Contains(secret));
        activities.Activities.SelectMany(static activity => activity.TagObjects).Should()
            .NotContain(static tag => tag.Value != null && tag.Value.ToString()!.Contains(secret));
    }

    [Fact]
    public async Task FR022_ACommand_IsAMessageOfItsQueue_WhichAnOperatorCanPauseOrTakeOut() {
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql);
        await using var caller = new CommandCaller(host.Services, "acme");
        var command = await caller.SendAsync(new UpdateKiosk("4.2"));
        var second = await caller.SendAsync(new UpdateKiosk("4.3"));
        var control = caller.Services.GetRequiredService<IQueueControl>();
        var queue = caller.Services.GetRequiredService<IQueueStore>();
        (await queue.ListAsync(new MessageFilter { Names = ["clients.command"] }, Ct)).Should().HaveCount(2)
            .And.OnlyContain(message => message.Key == $"client:4:acme/{caller.Principal}");

        await control.PauseAsync("clients.command", "maintenance", Ct);
        (await caller.TakeAsync()).Should().BeNull();
        await control.ResumeAsync("clients.command", Ct);
        (await caller.TakeAsync())!.Id.Should().Be(command);
        (await queue.CancelAsync(second, Ct)).Should().Be(MessageChange.Made);

        (await caller.StateAsync(second)).Should().Be(ClientCommandState.Cancelled);
    }

    // Devices will keep theirs in the same table (ADR-0293).
    [Fact]
    public async Task FR026_ACommandOfAnotherLayer_IsNotFoundListedTakenEndedOrCancelled() {
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql);
        await using var caller = new CommandCaller(host.Services);
        var command = await caller.SendAsync(new UpdateKiosk("4.2"));
        await ExecuteAsync(host, "UPDATE elarion_client_commands SET queue = 'devices.command'");

        (await caller.Commands.FindAsync(command, Ct)).Should().BeNull();
        (await caller.Commands.ListAsync(caller.Principal, cancellationToken: Ct)).Items.Should().BeEmpty();
        (await caller.Commands.CancelAsync(command, Ct)).Error.Code.Should().Be(ClientCommandErrorCodes.CommandNotFound);
        (await caller.TakeAsync()).Should().BeNull();
        (await caller.ReportAsync(command, ClientCommandState.Succeeded)).Should().BeNull();

        (await host.ScalarAsync<short>("SELECT state FROM elarion_client_commands")).Should().Be(0);
    }

    [Fact]
    public async Task FR010_TheQueuesWorker_EndsAnOverdueCommand_WhoseClientNeverReturns() {
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql);
        await using var caller = new CommandCaller(host.Services);
        var sent = await caller.SendAsync(new UpdateKiosk("4.2"));
        var waiting = await caller.SendAsync(new UpdateKiosk("4.2"));
        await caller.TakeAsync();
        caller.Time.Advance(TimeSpan.FromMinutes(2) + LedgerCommand.Grace);

        await host.Services.GetRequiredService<QueueWorker>().EndOverAsync();

        (await caller.StateAsync(sent)).Should().Be(ClientCommandState.Expired);
        (await caller.StateAsync(waiting)).Should().Be(ClientCommandState.Expired);
    }

    [Fact]
    public async Task FR013_FR020_UnderAStorePerTenant_ACommandIsInTheStoreOfItsTenant() {
        var catalog = await fixture.CreateDatabaseAsync(Ct);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(DeviceClock.Create());
        services.AddSingleton<ITenantResolver, NoTenantResolver>();
        services.AddElarionTenantStores(PostgreSqlTenantStores.On(catalog));
        services.AddSeveralNodes();
        services.AddElarionMigrations(static options => options.ApplyOnStartup = false);
        services.AddElarionPostgreSqlClientCommands();
        ClientCommandTestsModuleElarionModuleServices.ConfigureDefaultServices(services);
        await using var host = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await host.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);
        foreach (var tenant in new[] { "acme", "globex" })
            await host.GetRequiredService<ITenantStores>().ProvisionAsync(tenant, cancellationToken: Ct);
        await using var acme = new CommandCaller(host, "acme");
        await using var globex = new CommandCaller(host, "globex", acme.Principal);
        await using var none = new CommandCaller(host, null, acme.Principal);
        var watches = host.GetRequiredService<ClientCommandWatches>();
        await watches.StartAsync(Ct);
        await using (var watch = new Watch(acme)) {
            var first = await globex.SendAsync(new UpdateKiosk("4.1"));
            var second = (await none.Commands.SendAsync(acme.Principal, new UpdateKiosk("4.2"),
                new ClientCommandOptions { TenantId = "acme" }, Ct)).Value;

            await watch.HasAsync(second);
            (await acme.Commands.FindAsync(first, Ct)).Should().BeNull();
            (await globex.TakeAsync())!.Id.Should().Be(first);
            await watches.RunOnceAsync(Ct);
            watch.Commands.Should().Equal(second);
            await acme.ReportAsync(second, ClientCommandState.Succeeded);
        }

        await watches.StopAsync(Ct);
        // From the system scope: naming the tenant sends into its store, and entering it reads and cancels there.
        await using (var system = new CommandCaller(host, null, acme.Principal)) {
            using var every = system.Services.GetRequiredService<ITenantContext>().SystemScope();
            var sent = (await system.Commands.SendAsync(acme.Principal, new UpdateKiosk("4.3"),
                new ClientCommandOptions { TenantId = "acme" }, Ct)).Value;
            (await acme.Commands.FindAsync(sent, Ct))!.State.Should().Be(ClientCommandState.Waiting);
            var outside = async () => await system.Commands.CancelAsync(sent, Ct);
            await outside.Should().ThrowAsync<InvalidOperationException>().WithMessage("*in the store of a tenant*");
            using (system.Services.GetRequiredService<ITenantContext>().Scope("acme"))
                (await system.Commands.CancelAsync(sent, Ct)).Value.State.Should().Be(ClientCommandState.Cancelled);
        }

        await using var nobody = new CommandCaller(host, null, acme.Principal);
        Func<Task>[] refused = [
            async () => await nobody.SendAsync(new UpdateKiosk("4.2")),
            async () => await nobody.TakeAsync(),
            async () => await nobody.Commands.FindAsync(Guid.CreateVersion7(), Ct),
            async () => await nobody.Commands.ListAsync(nobody.Principal, cancellationToken: Ct)
        ];
        foreach (var call in refused)
            await call.Should().ThrowAsync<InvalidOperationException>().WithMessage("*in the store of a tenant*");
    }

    // Without statistics PostgreSQL expects one row of any equality, so an index that begins with the queue costs what the primary
    // key does, and it may read every command there is for the one it needs.
    [Fact]
    public async Task EachStep_ReadsOnlyTheCommandItIsAbout_WhileTheTableHasNoStatistics() {
        const string table = "elarion_client_commands";
        await using var host = await fixture.CreateHostAsync(StoreHost.Sql);
        await using var caller = new CommandCaller(host.Services);
        var command = await caller.SendAsync(new UpdateKiosk("4.2"));
        await ExecuteAsync(host,
            """
            ALTER TABLE elarion_client_commands SET (autovacuum_enabled = false);
            INSERT INTO elarion_client_commands (id, queue, principal_id, name, arguments, state, runs_for, created_at, expires_at)
            SELECT gen_random_uuid(), queue, 'other-' || n, name, arguments, state, runs_for, created_at, expires_at
            FROM elarion_client_commands, generate_series(1, 1000) n;
            """);
        await using var scope = host.CreateScope();
        await using var unitOfWork = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
        var (commands, inbox) = (scope.Get<IClientCommands>(), scope.Get<IClientCommandInbox>());

        var read = new Dictionary<string, long> {
            ["find"] = await RowsRead.OfAsync(scope.Session, table, async () => (await commands.FindAsync(command, Ct)).Should().NotBeNull()),
            ["take"] = await RowsRead.OfAsync(scope.Session, table, async () =>
                (await inbox.TakeAsync(caller.Principal, Ct))!.Id.Should().Be(command)),
            ["run"] = await RowsRead.OfAsync(scope.Session, table, () => ReportAsync(ClientCommandState.Running)),
            ["end"] = await RowsRead.OfAsync(scope.Session, table, () => ReportAsync(ClientCommandState.Succeeded))
        };

        await RowsRead.AssertNoStatisticsAsync(scope.Session, table);
        read.Should().OnlyContain(static step => step.Value > 0 && step.Value < 20);

        async Task ReportAsync(ClientCommandState state) {
            (await inbox.ReportAsync(caller.Principal, new ClientCommandReport { Id = command, State = state }, Ct))
                .Value!.State.Should().Be(state);
        }
    }

    private static async Task<Guid> SendAsync(StoreTestScope scope, CommandCaller to) {
        return (await scope.Get<IClientCommands>().SendAsync(to.Principal, new UpdateKiosk("4.2"), cancellationToken: Ct)).Value;
    }

    private static Task WaitsForALockAsync(StoreTestHost host) {
        return Eventually(async () => await host.ScalarAsync<long>(
            "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'") > 0);
    }

    private static Action<IServiceCollection> WithClockOf(StoreTestHost host) {
        return services => services.AddSingleton(host.Services.GetRequiredService<TimeProvider>());
    }

    private static async Task ExecuteAsync(StoreTestHost host, string sql) {
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }
}
