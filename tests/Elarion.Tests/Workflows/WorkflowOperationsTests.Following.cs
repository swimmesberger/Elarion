using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.ClientEvents;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Workflows;
using Elarion.Tests.Jobs;
using Elarion.Workflows;
using Elarion.Workflows.Operations;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Workflows;

// Spec 0083, FR-046: what a page that follows a run is told of the run itself.
public abstract partial class WorkflowOperationsTests {
    [Fact]
    public async Task Spec0083_FR046_ARunThatStartsFailsGoesOnAndEnds_IsToldItself_AndAPreviewTellsNothing() {
        var publisher = new WorkflowEventRecorder();
        var host = await OperationsHostAsync(configure: services => services.AddSingleton<IClientEventPublisher>(publisher));
        var tag = Tag();
        AppError? error = AppError.Internal("The ledger is busy.");
        Steps.On(tag, call => Task.FromResult(error is null
            ? Result<StepValue>.Success(new StepValue(call.Tag, 1))
            : Result<StepValue>.Failure(error)));
        WorkflowScripts.On(tag, static async (input, run) => {
            var booked = await run.StepAsync("book", new ReadStep(input.Tag));
            return booked.IsSuccess ? Result.Success() : booked.Error;
        });

        var run = (await StartAsync(host, tag, "book:1")).RunId;
        await ToldAsync(publisher, run, WorkflowRunState.Running);
        await DrainAsync(host);
        await ToldAsync(publisher, run, WorkflowRunState.Running, WorkflowRunState.Running);

        await OkAsync(await CallAsync<RetryRun, RepairedRun>(host, new RetryRun { Id = run, Preview = true }));
        await host.Services.GetRequiredService<WorkflowChangeFeed>().Sending;
        await ToldAsync(publisher, run, WorkflowRunState.Running, WorkflowRunState.Running);

        error = AppError.Conflict("The book is closed.");
        await OkAsync(await CallAsync<RetryRun, RepairedRun>(host, new RetryRun { Id = run }));
        await ToldAsync(publisher, run, WorkflowRunState.Running, WorkflowRunState.Running, WorkflowRunState.Running);
        await DrainAsync(host);
        await ToldAsync(publisher, run, WorkflowRunState.Running, WorkflowRunState.Running, WorkflowRunState.Running,
            WorkflowRunState.Failed);
        publisher.Of(run).Where(static p => p.Event.RunState is not null).Should().OnlyContain(static p =>
            p.Event.Step == null && p.Event.Position == null && p.Event.State == null
            && p.Event.Workflow == WorkflowTestRegistration.Scripted);
    }

    [Fact]
    public async Task Spec0083_FR046_ARunThatStallsGetsASignalGoesOnAndIsCancelled_IsToldItself() {
        var publisher = new WorkflowEventRecorder();
        var tag = Tag();
        WorkflowScripts.On(tag + "@v1", Deploy(tag, "backup", "deploy"));
        WorkflowScripts.On(tag + "@v2", Deploy(tag, "backup", "check", "deploy"));
        var v1 = await NodeAsync("v1");
        var run = (await StartAsync(v1, tag, "stack:7")).RunId;
        await WaitForRunAsync(v1, run, static r => r.Steps.Count == 3);
        await v1.StopWorkerAsync();
        var v2 = await NodeAsync("v2", v1, services => services.AddSingleton<IClientEventPublisher>(publisher));

        await v1.MakeDueAsync(run);
        await ToldAsync(publisher, run, WorkflowRunState.Stalled);
        await OkAsync(await CallAsync<SignalRun, SignalledRun>(v2,
            new SignalRun { Id = run, Signal = "veto", Value = Json("""{"granted":false}""") }));
        await ToldAsync(publisher, run, WorkflowRunState.Stalled, WorkflowRunState.Stalled);
        await WaitForIdleAsync(v2, run);
        await OkAsync(await CallAsync<AcceptRunChange, RepairedRun>(v2, new AcceptRunChange { Id = run }));
        await ToldAsync(publisher, run, WorkflowRunState.Stalled, WorkflowRunState.Stalled, WorkflowRunState.Running);
        await WaitForRunAsync(v2, run, static r => r.Steps.Count == 4);
        await OkAsync(await CallAsync<CancelRun, CancelledRun>(v2, new CancelRun { Id = run, Undo = false }));

        await ToldAsync(publisher, run, WorkflowRunState.Stalled, WorkflowRunState.Stalled, WorkflowRunState.Running,
            WorkflowRunState.Cancelled);
    }

    [Fact]
    public async Task Spec0083_FR046_AStartThatRollsBack_IsNotTold() {
        var publisher = new WorkflowEventRecorder();
        var host = await OperationsHostAsync(configure: services => services.AddSingleton<IClientEventPublisher>(publisher));
        Guid run;
        await using (var scope = host.CreateScope()) {
            await using var unit = await scope.Get<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, Ct);
            run = (await scope.Get<IWorkflows>().StartAsync<ScriptedWorkflow, ScriptInput>(new ScriptInput(Tag()), "book:1", Ct)).RunId;
        }

        await host.Services.GetRequiredService<WorkflowChangeFeed>().Sending;

        (await GetAsync(host, run)).Should().BeNull();
        publisher.Of(run).Should().BeEmpty();
    }

    // The states the subscribers in no tenant were told of the run itself, in order.
    private static async Task ToldAsync(WorkflowEventRecorder publisher, Guid runId, params WorkflowRunState[] states) {
        WorkflowRunState[] Told() => [.. publisher.Of(runId).Select(static p => p.Event.RunState).OfType<WorkflowRunState>()];

        await Wait.UntilAsync(() => Told().Length >= states.Length);
        Told().Should().Equal(states);
    }

    // No advance of the run is running or due: a repair refuses one that is.
    private static Task WaitForIdleAsync(JobTestHost host, Guid runId) {
        return Wait.UntilAsync(async () => {
            await using var scope = host.CreateScope();
            var found = await scope.Get<WorkflowRunStore>().FindMessagesAsync(WorkflowTestRegistration.Scripted, runId, Ct);
            return found.Count == 0;
        });
    }
}
