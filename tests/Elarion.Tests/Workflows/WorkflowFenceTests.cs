using System.Data;
using System.Data.Common;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Results;
using Elarion.Abstractions.Workflows;
using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Jobs;
using Elarion.Workflows;
using Elarion.Workflows.Operations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Elarion.Tests.Workflows;

/// <summary>The fence of an advance (ADR-0325) on PostgreSQL, and what it costs there.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlWorkflowFenceTests(PostgreSqlJobStoreFixture fixture)
    : WorkflowFenceTests(fixture), IClassFixture<PostgreSqlJobStoreFixture> {
    [Fact]
    public async Task AnAdvance_CommitsItsStepAndItsEnd_AndNothingBeforeThem() {
        var trips = new RoundTrips();
        var host = await HostAsync(configure: services => {
            trips.AddTo(services);
            WorkflowTestRegistration.Add(services, Steps);
        });
        var tag = Tag();
        WorkflowScripts.On(tag, static async (input, run) => {
            var step = await run.StepAsync("write", new WriteStep(input.Tag));
            return step.IsSuccess ? Result.Success() : step.Error;
        });
        // The first drain has what a host does once.
        await StartAsync(host, tag, "warm");
        await host.DrainDueAsync();
        var start = await StartAsync(host, tag, "counted");
        trips.Clear();

        await host.DrainDueAsync();
        // The worker renews its lease beside them.
        var commits = trips.Committed.Where(static text => text.Contains("elarion_queue_messages", StringComparison.Ordinal)
            || text.Contains("elarion_workflow", StringComparison.Ordinal)).ToList();
        // Up to the end of the message, which commits with the run's: what follows is the test's own look at the run.
        var ofRun = trips.Sent.TakeWhile(static text => !text.Contains("DELETE FROM elarion_queue_messages", StringComparison.Ordinal))
            .Where(static text => text.Contains("elarion_workflow", StringComparison.Ordinal)).ToList();

        (await StateAsync(host, start.RunId)).Should().Be(WorkflowRunState.Succeeded);
        commits.Should().HaveCount(3,
            "the claim of the message, the step and the end of the run commit, and not " + string.Join("\n---\n", commits));
        // The run with its records, the first hold, the step's record, the second hold and the end.
        ofRun.Should().HaveCount(5, string.Join("\n", ofRun));
    }

    [Fact]
    public async Task AMessage_IsPassedOverByATakeover_WhileATransactionOfItsAdvanceIsOpen() {
        var host = await HostAsync(configure: services => WorkflowTestRegistration.Add(services, Steps));
        var tag = Tag();
        var free = new List<long>();
        Steps.On(tag, async call => {
            // As a worker that takes over the messages of a lost one looks for them.
            free.Add(await FreeMessagesAsync(host));
            return new StepValue(call.Tag, call.Number);
        });
        WorkflowScripts.On(tag, static async (input, run) => {
            foreach (var name in new[] { "first", "second" })
                if (await run.StepAsync(name, new WriteStep(input.Tag)) is { IsSuccess: false } failed) return failed.Error;
            return Result.Success();
        });

        var start = await StartAsync(host, tag, "passed-over");
        await host.DrainDueAsync();

        free.Should().Equal(0, 0);
        (await StateAsync(host, start.RunId)).Should().Be(WorkflowRunState.Succeeded);
    }

    // An advance that began in between would go on with the records from before: a repaired step would not run again, and a run that
    // was cancelled would send its next step.
    [Theory]
    [InlineData("retryFrom", "DELETE FROM elarion_workflow_steps")]
    [InlineData("cancel", "UPDATE elarion_workflow_runs SET cancel_mode")]
    [InlineData("cancel with undo", "UPDATE elarion_workflow_runs SET cancel_mode")]
    public async Task NoAdvanceBegins_WhileARunIsRepairedOrCancelled(string change, string statement) {
        var host = await HostAsync(configure: services => WorkflowTestRegistration.Add(services, Steps));
        var tag = Tag();
        WorkflowScripts.On(tag, static async (input, run) => {
            foreach (var name in new[] { "first", "second" })
                if (await run.StepAsync(name, new WriteStep(input.Tag)) is { IsSuccess: false } failed) return failed.Error;
            await run.WaitAsync(ScriptedWorkflow.Approval, TimeSpan.FromDays(3));
            return Result.Success();
        });
        var start = await StartAsync(host, tag, "changed");
        await host.DrainDueAsync();
        long? free = null;
        var before = new BeforeTheStatement(statement, () => free = FreeMessagesAsync(host).GetAwaiter().GetResult());

        using (SqlCommandListeners.Add(before)) {
            await using var scope = host.CreateScope();
            if (change == "retryFrom")
                (await scope.Get<WorkflowRunRepairs>().RetryFromAsync(start.RunId, "second", Ct)).IsSuccess.Should().BeTrue();
            else
                await scope.Get<IWorkflows>().CancelAsync(start.RunId, undo: change != "cancel", Ct);
        }

        free.Should().Be(0, "a worker passes over the message until the change commits");
        await host.DrainDueAsync();
        Steps.CallsOf(tag).Should().HaveCount(change == "retryFrom" ? 3 : 2);
    }

    // A cancel locks the run and then its messages, an advance its message and then the run.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACancel_AndTheRecordOfAStepThatActed_DoNotWaitForEachOther(bool undo) {
        var host = await HostAsync(configure: services => WorkflowTestRegistration.Add(services, Steps, drain: false));
        await host.StartWorkerAsync();
        var tag = Tag();
        var undone = tag + "-undo";
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Steps.On(tag, async call => {
            reached.TrySetResult();
            await release.Task;
            return new StepValue(call.Tag, call.Number);
        });
        WorkflowScripts.On(tag, async (input, run) => {
            var charged = await run.StepAsync("charge", new OnceStep(input.Tag, 2), undo: _ => new ReadStep(undone, 2));
            return charged.IsSuccess ? Result.Success() : charged.Error;
        });
        var start = await StartAsync(host, tag, "crossed");
        await reached.Task.WaitAsync(Wait.Default, Ct);
        // The cancel has the run and not yet its messages when the step's answer comes, and goes on once the record waits for the run.
        var before = new BeforeTheStatement("m.order_no IS NOT NULL AND m.state IN ('waiting', 'blocked')", () => {
            release.TrySetResult();
            Wait.UntilAsync(() => SomebodyWaitsForALockAsync(host)).GetAwaiter().GetResult();
        });

        WorkflowCancelOutcome outcome;
        using (SqlCommandListeners.Add(before)) {
            await using var scope = host.CreateScope();
            outcome = await scope.Get<IWorkflows>().CancelAsync(start.RunId, undo, Ct);
        }

        outcome.Should().Be(WorkflowCancelOutcome.StopRequested);
        WorkflowRunInfo? run = null;
        await Wait.UntilAsync(async () => (run = await InfoAsync(host, start.RunId)).State != WorkflowRunState.Running);
        run!.State.Should().Be(WorkflowRunState.Cancelled);
        run.UndoIncomplete.Should().BeFalse();
        run.Steps.Select(static step => step.Name).Should().Equal(undo ? ["charge", "@undo:charge"] : ["charge"]);
        Steps.CallsOf(tag).Should().ContainSingle();
        Steps.CallsOf(undone).Should().HaveCount(undo ? 1 : 0);
    }

    private static Task<long> FreeMessagesAsync(JobTestHost host) {
        return Task.Run(() => OtherAsync<long>(host,
            "SELECT count(*) FROM (SELECT 1 FROM elarion_queue_messages FOR UPDATE SKIP LOCKED) m"), Ct);
    }

    private static Task<bool> SomebodyWaitsForALockAsync(JobTestHost host) {
        return Task.Run(() => OtherAsync<bool>(host,
            "SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock')"), Ct);
    }

    // The claim commits while the change waits for the message: what the change does follows from what it finds then.
    [Theory]
    [InlineData("retryFrom")]
    [InlineData("cancel")]
    public async Task ARepairAndACancel_SeeTheAdvanceThatWasBeingClaimed(string change) {
        var host = await HostAsync(configure: services => WorkflowTestRegistration.Add(services, Steps));
        var tag = Tag();
        WorkflowScripts.On(tag, static async (input, run) => {
            await run.StepAsync("first", new WriteStep(input.Tag));
            await run.WaitAsync(ScriptedWorkflow.Approval, TimeSpan.FromDays(3));
            return Result.Success();
        });
        var start = await StartAsync(host, tag, "claimed");
        await host.DrainDueAsync();
        await using var other = new NpgsqlConnection(((StoreTestHost)host.Inner).ConnectionString);
        await other.OpenAsync(Ct);
        await using var claim = await other.BeginTransactionAsync(Ct);
        await using (var command = new NpgsqlCommand("UPDATE elarion_queue_messages SET state = 'running', attempt = attempt + 1", other, claim))
            (await command.ExecuteNonQueryAsync(Ct)).Should().Be(1);

        await using var scope = host.CreateScope();
        var changed = change == "retryFrom"
            ? RepairAsync()
            : Task.Run(async () => (await scope.Get<IWorkflows>().CancelAsync(start.RunId, undo: false, Ct)).ToString(), Ct);
        await Wait.UntilAsync(() => SomebodyWaitsForALockAsync(host));
        await claim.CommitAsync(Ct);

        (await changed.WaitAsync(Wait.Default, Ct)).Should()
            .Be(change == "retryFrom" ? WorkflowOperationErrors.Advancing : nameof(WorkflowCancelOutcome.StopRequested));
        (await InfoAsync(host, start.RunId)).Steps.Should().Contain(static step => step.Name == "first");

        Task<string> RepairAsync() => Task.Run(
            async () => (await scope.Get<WorkflowRunRepairs>().RetryFromAsync(start.RunId, "first", Ct)).Error?.Code ?? "repaired", Ct);
    }

    [Fact]
    public async Task ACancelWithAnOlderSnapshot_DoesNotEndTheRunTheUpkeepWoke() {
        var host = await HostAsync(configure: services => WorkflowTestRegistration.Add(services, Steps));
        var tag = Tag();
        WorkflowScripts.On(tag, static async (_, run) => {
            await run.WaitAsync(ScriptedWorkflow.Approval, TimeSpan.FromDays(3));
            return Result.Success();
        });
        var start = await StartAsync(host, tag, "snapshot");
        await host.DrainDueAsync();
        // As a build that did not fit left it: stalled, and without a message.
        await host.ExecuteAsync($"UPDATE elarion_workflow_runs SET stalled_on_utc = {DateTimeOffset.UtcNow}, stall_build = {"former"}");
        await host.ExecuteAsync($"DELETE FROM elarion_queue_messages");
        await using var scope = host.CreateScope();
        await using (await scope.Get<IUnitOfWork>().BeginAsync(new UnitOfWorkOptions { IsolationLevel = IsolationLevel.RepeatableRead }, Ct)) {
            (await scope.Get<IWorkflows>().GetAsync(start.RunId, Ct))!.State.Should().Be(WorkflowRunState.Stalled);
            await host.Services.GetRequiredService<WorkflowUpkeep>().RunAsync(Ct);

            var cancel = async () => await scope.Get<IWorkflows>().CancelAsync(start.RunId, undo: false, Ct);

            (await cancel.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.SerializationFailure);
        }

        (await StateAsync(host, start.RunId)).Should().Be(WorkflowRunState.Stalled);
    }

    // On a connection of its own, beside the transaction under test.
    private static async Task<T> OtherAsync<T>(JobTestHost host, string sql) {
        await using var other = new NpgsqlConnection(((StoreTestHost)host.Inner).ConnectionString);
        await other.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, other);
        return (T)(await command.ExecuteScalarAsync(Ct))!;
    }

    private sealed class BeforeTheStatement(string text, Action action) : ISqlCommandListener {
        private int _fired;

        public void OnCommand(DbCommand command) {
            if (command.CommandText.Contains(text, StringComparison.Ordinal) && Interlocked.Exchange(ref _fired, 1) == 0) action();
        }
    }
}

/// <summary>The fence of an advance (ADR-0325) on SQLite.</summary>
public sealed class SqliteWorkflowFenceTests(SqliteJobStoreFixture fixture)
    : WorkflowFenceTests(fixture), IClassFixture<SqliteJobStoreFixture>;

/// <summary>
/// An advance whose message another worker took over writes nothing more: not in the first of its transactions, and not in a later
/// one, whatever it wrote before.
/// </summary>
public abstract class WorkflowFenceTests(IJobStoreFixture fixture) : JobStoreTestBase(fixture) {
    protected StepScript Steps { get; } = new();

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task AnAdvanceWhoseMessageWasTakenOver_WritesNothingMore(int stepsBefore) {
        var host = await HostAsync(configure: services => WorkflowTestRegistration.Add(services, Steps));
        var tag = Tag();
        var lost = tag + "-lost";
        // Outside a transaction, as a step that calls another system and comes back too late.
        Steps.On(lost, async call => {
            (await host.ExecuteAsync(
                $"UPDATE elarion_queue_messages SET attempt = attempt + 1 WHERE state = {"running"}")).Should().Be(1);
            return new StepValue(call.Tag, call.Number);
        });
        WorkflowScripts.On(tag, async (input, run) => {
            for (var number = 0; number < stepsBefore; number++)
                if (await run.StepAsync($"write-{number}", new WriteStep(input.Tag)) is { IsSuccess: false } failed) return failed.Error;
            if (await run.StepAsync("lost", new OnceStep(lost)) is { IsSuccess: false } late) return late.Error;
            var after = await run.StepAsync("after", new WriteStep(input.Tag));
            return after.IsSuccess ? Result.Success() : after.Error;
        });

        var start = await StartAsync(host, tag, "taken");
        await host.DrainDueAsync();

        var run = await InfoAsync(host, start.RunId);
        run.State.Should().Be(WorkflowRunState.Running);
        run.Error.Should().BeNull();
        run.Steps.Select(static step => step.Name).Should().Equal(Enumerable.Range(0, stepsBefore).Select(static n => $"write-{n}"));
        run.Advances.Should().Be(stepsBefore == 0 ? 0 : 1, "the first write counts the advance");
        (await host.CountBusinessRowsAsync(tag)).Should().Be(stepsBefore);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ARunAskedToStop_WhoseMessageWasTakenOver_IsEndedByTheNextWorkerAlone(bool undo, bool succeeds) {
        var host = await HostAsync(configure: services => WorkflowTestRegistration.Add(services, Steps));
        var tag = Tag();
        var lost = tag + "-lost";
        var undone = tag + "-undo";
        var runId = Guid.Empty;
        Steps.On(lost, async call => {
            var other = Guid.CreateVersion7();
            (await host.ExecuteAsync(
                $"UPDATE elarion_queue_messages SET worker_id = {other}, attempt = attempt + 1 WHERE state = {"running"}")).Should().Be(1);
            await using var scope = host.CreateScope();
            (await scope.Get<IWorkflows>().CancelAsync(runId, undo, Ct)).Should().Be(WorkflowCancelOutcome.StopRequested);
            return succeeds ? new StepValue(call.Tag, call.Number) : AppError.BusinessRule("The call was broken off.");
        });
        WorkflowScripts.On(tag, async (input, run) => {
            await run.StepAsync("write", new WriteStep(input.Tag, 1), undo: _ => new ReadStep(undone, 1));
            await run.StepAsync("lost", new OnceStep(lost, 2), undo: _ => new ReadStep(undone, 2));
            return Result.Success();
        });
        runId = (await StartAsync(host, tag, "stopped")).RunId;

        await host.DrainDueAsync();

        var held = await InfoAsync(host, runId);
        held.State.Should().Be(WorkflowRunState.Running, "the worker that lost the message does not end the run");
        held.Steps.Select(static step => step.Name).Should().Equal("write");
        Steps.CallsOf(undone).Should().BeEmpty();

        // The message of the cancel, once the other worker is through with the one it took over.
        (await host.ExecuteAsync($"DELETE FROM elarion_queue_messages WHERE state = {"running"}")).Should().Be(1);
        await host.DrainDueAsync();

        var ended = await InfoAsync(host, runId);
        ended.State.Should().Be(WorkflowRunState.Cancelled);
        ended.Steps.Select(static step => step.Name).Should().Equal(undo ? ["write", "@undo:write"] : ["write"]);
        Steps.CallsOf(lost).Should().ContainSingle("a run asked to stop sends no step again");
        Steps.CallsOf(undone).Select(static call => call.Number).Should().Equal(undo ? [1] : []);
    }

    protected static async Task<WorkflowStart> StartAsync(JobTestHost host, string tag, string key) {
        await using var scope = host.CreateScope();
        return await scope.Get<IWorkflows>().StartAsync<ScriptedWorkflow, ScriptInput>(new ScriptInput(tag), key, Ct);
    }

    protected static async Task<WorkflowRunState> StateAsync(JobTestHost host, Guid runId) => (await InfoAsync(host, runId)).State;

    protected static async Task<WorkflowRunInfo> InfoAsync(JobTestHost host, Guid runId) {
        await using var scope = host.CreateScope();
        return (await scope.Get<IWorkflows>().GetAsync(runId, Ct))!;
    }
}
