using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Results;
using Elarion.Abstractions.Workflows;
using Elarion.Jobs;
using Elarion.Tests.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Workflows;

/// <summary>The steps of plain commands (spec 0083, FR-010, FR-025) on PostgreSQL. Skips when Docker is unavailable.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlWorkflowPlainStepTests(PostgreSqlJobStoreFixture fixture)
    : WorkflowPlainStepTests(fixture), IClassFixture<PostgreSqlJobStoreFixture>;

/// <summary>The steps of plain commands (spec 0083, FR-010, FR-025) on SQLite.</summary>
public sealed class SqliteWorkflowPlainStepTests(SqliteJobStoreFixture fixture)
    : WorkflowPlainStepTests(fixture), IClassFixture<SqliteJobStoreFixture>;

/// <summary>
/// A step whose request is a plain <see cref="ICommand"/>, handled by an <see cref="IHandler{T}"/> that answers
/// <see cref="Result"/>: the method sends it without type arguments and without a response type on the command, gets the
/// handler's <see cref="Result"/>, and the run records it as the step of <see cref="Unit"/> it is, so either form replays
/// the other's record. A plain command is an undo too, of a plain step or of one that answers a value. On a fresh
/// database per test, the runs advancing on the test support's drain with the test host's replay check.
/// </summary>
public abstract class WorkflowPlainStepTests(IJobStoreFixture fixture) : JobStoreTestBase(fixture) {
    private StepScript Steps { get; } = new();

    [Fact]
    public async Task Spec0083_FR008_APlainCommand_IsAStepWithoutTypeArguments_AndItsResultIsTheHandlers() {
        var host = await WorkflowHostAsync();
        var tag = Tag();
        var refused = tag + "-refused";
        Steps.On(refused, static _ => Task.FromResult(Result<StepValue>.Failure(AppError.Validation("The agency refused."))));
        WorkflowScripts.On(tag, async (input, run) => {
            Result reminded = await run.StepAsync("remind", new PlainStep(input.Tag, 1));
            if (!reminded.IsSuccess) return reminded.Error;

            Result handedOver = await run.StepAsync("hand-over", new PlainStep(refused, 2));
            return handedOver.IsSuccess ? Result.Success() : handedOver.Error;
        });

        var start = await StartAsync(host, tag, "invoice:1");
        await DrainAsync(host);

        var run = await GetAsync(host, start.RunId);
        run!.State.Should().Be(WorkflowRunState.Failed);
        run.Error!.Message.Should().Be("The agency refused.", "the failed plain step answered the handler's error");
        run.Steps.Select(static s => (s.Name, s.State)).Should().Equal(
            ("remind", WorkflowStepState.Succeeded), ("hand-over", WorkflowStepState.Failed));
        Steps.CallsOf(tag).Should().ContainSingle("the replay answered the step from its record");
        (await host.CountBusinessRowsAsync(tag)).Should().Be(1, "the plain step ran in the command transaction");
    }

    [Fact]
    public async Task Spec0083_FR009_APlainStep_IsRecordedAsTheStepOfUnit_SoEitherFormReplaysTheOthersRecord() {
        var host = await WorkflowHostAsync();
        var tag = Tag();
        var calls = 0;
        WorkflowScripts.On(tag, async (input, run) => {
            // The advance sends the step of Unit; the test host's replay after it asks for the plain form, then the other way.
            var sent = Interlocked.Increment(ref calls) % 2 == 1
                ? (await run.StepAsync<PlainStep, Unit>("remind", new PlainStep(input.Tag))).IsSuccess
                : (await run.StepAsync("remind", new PlainStep(input.Tag))).IsSuccess;
            if (!sent) return AppError.Internal("The reminder was not sent.");

            await run.WaitAsync(ScriptedWorkflow.Approval, TimeSpan.FromDays(1));
            Result closed = await run.StepAsync("close", new PlainStep(input.Tag, 2));
            return closed;
        });

        var start = await StartAsync(host, tag, "invoice:2");
        (await DrainAsync(host)).Should().ContainSingle().Which.Error.Should().BeNull("the replay matched the record");
        await SignalAsync(host, "invoice:2");
        (await DrainAsync(host)).Should().ContainSingle().Which.Error.Should().BeNull("the replay matched the record");

        calls.Should().BeGreaterThanOrEqualTo(4, "each advance and each replay ran the method");
        var run = await GetAsync(host, start.RunId);
        run!.State.Should().Be(WorkflowRunState.Succeeded);
        run.Steps.Select(static s => s.Name).Should().Equal("remind", "@signal:approval#1", "close");
        Steps.CallsOf(tag).Select(static c => c.Number).Should().Equal([0, 2], "each step ran once");
    }

    [Fact]
    public async Task Spec0083_FR025_FR026_APlainCommand_UndoesAPlainStep_AndAStepThatAnswersAValue_AndAPlainStepTakesATypedUndo() {
        var host = await WorkflowHostAsync();
        var tag = Tag();
        var undo = tag + "-undo";
        var refused = tag + "-ship";
        Steps.On(refused, static _ => Task.FromResult(Result<StepValue>.Failure(AppError.Validation("The parcel was refused."))));
        WorkflowScripts.On(tag, async (input, run) => {
            Result reserved = await run.StepAsync("reserve", new PlainStep(input.Tag, 1), undo: _ => new PlainStep(undo, 1));
            Result<StepValue> charged = await run.StepAsync("charge", new WriteStep(input.Tag, 2),
                undo: r => new PlainStep(undo, r?.Number ?? -1));
            Result notified = await run.StepAsync("notify", new PlainStep(input.Tag, 3), undo: _ => new ReadStep(undo, 3));
            var ship = await run.StepAsync("ship", new PlainStep(refused, 4));
            return reserved.IsSuccess && charged.IsSuccess && notified.IsSuccess && ship.IsSuccess
                ? Result.Success()
                : ship.Error;
        });

        var start = await StartAsync(host, tag, "order:1");
        await DrainAsync(host);

        var run = await GetAsync(host, start.RunId);
        run!.State.Should().Be(WorkflowRunState.Failed);
        run.UndoIncomplete.Should().BeFalse();
        run.Steps.Select(static s => (s.Name, s.State)).Should().Equal(
            ("reserve", WorkflowStepState.Succeeded), ("charge", WorkflowStepState.Succeeded),
            ("notify", WorkflowStepState.Succeeded), ("ship", WorkflowStepState.Failed),
            ("@undo:notify", WorkflowStepState.Succeeded), ("@undo:charge", WorkflowStepState.Succeeded),
            ("@undo:reserve", WorkflowStepState.Succeeded));
        Steps.CallsOf(undo).Select(static c => (c.Request.GetType().Name, c.Number)).Should().Equal(
            [(nameof(ReadStep), 3), (nameof(PlainStep), 2), (nameof(PlainStep), 1)],
            "the last step's undo first, each by its own handler, the charge's made from its answer");
    }

    private Task<JobTestHost> WorkflowHostAsync() {
        return HostAsync(configure: services => WorkflowTestRegistration.Add(services, Steps));
    }

    private static async Task<WorkflowStart> StartAsync(JobTestHost host, string tag, string key) {
        await using var scope = host.CreateScope();
        return await scope.Get<IWorkflows>().StartAsync<ScriptedWorkflow, ScriptInput>(new ScriptInput(tag), key, Ct);
    }

    private static async Task SignalAsync(JobTestHost host, string key) {
        await using var scope = host.CreateScope();
        (await scope.Get<IWorkflows>().SignalAsync(ScriptedWorkflow.Approval, key, new Approval(true), Ct))
            .Should().Be(WorkflowSignalOutcome.Accepted);
    }

    private static async Task<WorkflowRunInfo?> GetAsync(JobTestHost host, Guid runId) {
        await using var scope = host.CreateScope();
        return await scope.Get<IWorkflows>().GetAsync(runId, Ct);
    }

    private static async Task<IReadOnlyList<JobAttemptReport>> DrainAsync(JobTestHost host) {
        return await host.Services.GetRequiredService<IJobTestSupport>()
            .RunDueAsync(host.Services.GetRequiredService<IServiceScopeFactory>(), 100, Ct);
    }
}
