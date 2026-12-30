using System.Diagnostics;
using System.Globalization;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Workflows;
using Elarion.Jobs;
using Elarion.Queues;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Jobs;
using Elarion.Tests.Services;
using Elarion.Workflows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.Workflows;

/// <summary>The telemetry of workflows (spec 0083, FR-048) on PostgreSQL. Skips when Docker is unavailable.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlWorkflowTelemetryTests(PostgreSqlJobStoreFixture fixture)
    : WorkflowTelemetryTests(fixture), IClassFixture<PostgreSqlJobStoreFixture>;

/// <summary>The telemetry of workflows (spec 0083, FR-048) on SQLite.</summary>
public sealed class SqliteWorkflowTelemetryTests(SqliteJobStoreFixture fixture)
    : WorkflowTelemetryTests(fixture), IClassFixture<SqliteJobStoreFixture>;

/// <summary>The workflow of the telemetry tests, registered under a name of each test's own.</summary>
public sealed class CountedWorkflow : IWorkflow<ScriptInput> {
    public static readonly Signal<Approval> Approval = new("approval");

    public ValueTask<Result> RunAsync(ScriptInput input, IWorkflowRun run) => WorkflowScripts.RunAsync(input, run);
}

/// <summary>The command of a job the telemetry tests name as they need.</summary>
public sealed class NamedPlainJob : ICommand;

/// <summary>
/// The telemetry of workflows (spec 0083, FR-048): every advance is a span under the trace that started the run, also after
/// a wait, with a span per step that did work under it; the runs are counted by workflow and outcome, each once, as it
/// committed. Each test registers its workflow under a name of its own, so what it asserts on is its own though the
/// collectors listen process-wide.
/// </summary>
public abstract class WorkflowTelemetryTests(IJobStoreFixture fixture) : JobStoreTestBase(fixture) {
    private static readonly DateTimeOffset Start = new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);

    private readonly string _name = "tel." + Guid.NewGuid().ToString("N");

    private StepScript Steps { get; } = new();

    private FakeTimeProvider Clock { get; } = new(Start);

    [Fact]
    public async Task Spec0083_FR048_EachAdvanceAndEachStep_AreSpansUnderTheTraceThatStartedTheRun_AlsoAfterAWait() {
        using var spans = new ActivityCollector(WorkflowTelemetry.ActivitySourceName);
        var host = await DrainedHostAsync();
        var tag = Tag();
        WorkflowScripts.On(tag, static async (input, run) => {
            var prepared = await run.StepAsync("prepare", new ReadStep(input.Tag));
            if (!prepared.IsSuccess) return prepared.Error;

            var approval = await run.WaitAsync(CountedWorkflow.Approval, TimeSpan.FromDays(3));
            if (approval is not { Granted: true }) return AppError.BusinessRule("Not approved.");

            var deployed = await run.StepAsync("deploy", new WriteStep(input.Tag));
            return deployed.IsSuccess ? Result.Success() : deployed.Error;
        });
        WorkflowStart start;
        ActivityTraceId trace;
        using (var starter = new Activity("test start").Start()) {
            trace = starter.TraceId;
            start = await StartAsync(host, tag, "secret-key:1");
        }

        await DrainAsync(host);
        Clock.Advance(TimeSpan.FromHours(5));
        await SignalAsync(host, "secret-key:1", new Approval(true, "approver-x9"));
        await DrainAsync(host);

        var mine = spans.Activities.Where(a => Equals(a.GetTag(WorkflowTelemetry.RunIdTag), start.RunId)).ToList();
        mine.Should().OnlyContain(a => a.TraceId == trace, "every span of the run is in the trace that started it");
        var advances = mine.Where(a => a.DisplayName == $"workflow {_name}").OrderBy(static a => a.StartTimeUtc).ToList();
        advances.Should().HaveCount(2, "the wait ended the first advance, and the signal began the second");
        advances.Select(static a => a.GetTag(WorkflowTelemetry.OutcomeTag)).Should().Equal("waiting", "succeeded");
        advances.Should().OnlyContain(a => Equals(a.GetTag(WorkflowTelemetry.NameTag), _name));

        var prepare = Step(mine, "prepare");
        prepare.DisplayName.Should().Be("workflow step");
        prepare.ParentSpanId.Should().Be(advances[0].SpanId);
        prepare.GetTag(WorkflowTelemetry.KindTag).Should().Be("step");
        prepare.GetTag(WorkflowTelemetry.PositionTag).Should().Be(1);
        prepare.GetTag(WorkflowTelemetry.OutcomeTag).Should().Be("succeeded");
        var waits = mine.Where(static a => a.DisplayName == "workflow wait").OrderBy(static a => a.StartTimeUtc).ToList();
        waits.Select(static a => (a.GetTag(WorkflowTelemetry.OutcomeTag), a.ParentSpanId))
            .Should().Equal(("waiting", advances[0].SpanId), ("succeeded", advances[1].SpanId));
        waits.Should().OnlyContain(static a => Equals(a.GetTag(WorkflowTelemetry.StepTag), "@signal:approval#1"));
        var deploy = Step(mine, "deploy");
        deploy.ParentSpanId.Should().Be(advances[1].SpanId);
        deploy.GetTag(WorkflowTelemetry.OutcomeTag).Should().Be("succeeded");
        mine.Count(static a => Equals(a.GetTag(WorkflowTelemetry.StepTag), "prepare")).Should().Be(1,
            "the second advance answered 'prepare' from its record");
        mine.SelectMany(static a => a.TagObjects).Select(static t => Convert.ToString(t.Value, CultureInfo.InvariantCulture))
            .Should().NotContain(v => v != null && (v.Contains("secret-key") || v.Contains("approver-x9") || v.Contains(tag)),
                "a span carries no key, input, request or answer");
    }

    [Fact]
    public void AnAdvance_IsInTheTraceOfTheStart_AlsoWithoutAListener() {
        using var message = new System.Diagnostics.Activity("message").Start();
        using (var advance = WorkflowTelemetry.StartAdvance("test", Guid.NewGuid(), 2, "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-00"))
            System.Diagnostics.Activity.Current!.TraceId.ToHexString().Should().Be("0af7651916cd43dd8448eb211c80319c");
        System.Diagnostics.Activity.Current.Should().BeSameAs(message);
    }

    [Fact]
    public async Task Spec0083_FR048_AStepThatRunsAsAJob_IsASpanForItsEnqueueAndOneForItsAnswer_AndItsJobJoinsTheTrace() {
        using var spans = new ActivityCollector(WorkflowTelemetry.ActivitySourceName, QueueTelemetry.ActivitySourceName);
        var host = await DrainedHostAsync();
        var tag = Tag();
        WorkflowScripts.On(tag, static async (input, run) => {
            var built = await run.StepAsync("build", new JobStep(input.Tag));
            return built.IsSuccess ? Result.Success() : built.Error;
        });
        WorkflowStart start;
        ActivityTraceId trace;
        using (var starter = new Activity("test start").Start()) {
            trace = starter.TraceId;
            start = await StartAsync(host, tag, "job-key:1");
        }

        await DrainAsync(host);

        var mine = spans.Activities.Where(a => Equals(a.GetTag(WorkflowTelemetry.RunIdTag), start.RunId)).ToList();
        var jobSpans = mine.Where(static a => a.DisplayName == "workflow job").OrderBy(static a => a.StartTimeUtc).ToList();
        jobSpans.Select(static a => a.GetTag(WorkflowTelemetry.OutcomeTag)).Should().Equal("waiting", "succeeded");
        jobSpans.Should().OnlyContain(a => a.TraceId == trace && Equals(a.GetTag(WorkflowTelemetry.StepTag), "build"));
        // The collector hears every test that runs at the same time, and the variant of this class on the other store
        // runs the same step job: the span of this test's job is the one in its trace.
        var stepJob = spans.Activities.Should().ContainSingle(a => a.DisplayName == $"queue job:{WorkflowTestRegistration.StepJob}"
                                                                   && a.TraceId == trace,
            "the step's job was enqueued under the step's span").Which;
        stepJob.ParentSpanId.Should().Be(jobSpans[0].SpanId);
    }

    [Fact]
    public async Task Spec0083_FR048_Runs_AreCountedByWorkflowAndOutcome_EachOnce_WithBoundedTags() {
        using var meters = new MeterCollector(WorkflowTelemetry.MeterName);
        var host = await DrainedHostAsync();
        var succeeds = Tag();
        var fails = Tag();
        var waits = Tag();
        WorkflowScripts.On(succeeds, static async (input, run) => {
            var step = await run.StepAsync("only", new ReadStep(input.Tag));
            return step.IsSuccess ? Result.Success() : step.Error;
        });
        WorkflowScripts.On(fails, static (_, _) => ValueTask.FromResult<Result>(AppError.BusinessRule("Decided to stop.")));
        WorkflowScripts.On(waits, static async (_, run) => {
            await run.WaitAsync(CountedWorkflow.Approval, TimeSpan.FromDays(3));
            return Result.Success();
        });
        await StartAsync(host, succeeds, "order:1");
        await StartAsync(host, fails, "order:2");
        var waiting = await StartAsync(host, waits, "order:3");
        (await StartAsync(host, waits, "order:3")).Outcome.Should().Be(WorkflowStartOutcome.AlreadyRunning);
        await DrainAsync(host);

        await using (var scope = host.CreateScope())
            (await scope.Get<IWorkflows>().CancelAsync(waiting.RunId, undo: false, Ct)).Should().Be(WorkflowCancelOutcome.Cancelled);

        Sum(meters, "elarion.workflows.runs.started").Should().Be(3, "a start that found the open run started none");
        Outcomes(meters, "elarion.workflows.runs.ended").Should().BeEquivalentTo(["succeeded", "failed", "cancelled"]);
        Outcomes(meters, "elarion.workflows.advances").Should().BeEquivalentTo(["succeeded", "failed", "waiting"]);
        Of(meters, "elarion.workflows.steps").Select(static m => (m.Tags[WorkflowTelemetry.KindTag], m.Tags[WorkflowTelemetry.OutcomeTag]))
            .Should().BeEquivalentTo([("step", "succeeded"), ("wait", "waiting")]);
        Of(meters, "elarion.workflows.runs.stalled").Should().BeEmpty();
        Of(meters, null).SelectMany(static m => m.Tags.Keys).Distinct().Should()
            .BeSubsetOf([WorkflowTelemetry.NameTag, WorkflowTelemetry.OutcomeTag, WorkflowTelemetry.KindTag],
                "a metric carries no key, step name, tenant or id");
    }

    [Fact]
    public async Task Spec0083_FR048_AStartInATransactionThatRollsBack_IsNotCounted() {
        using var meters = new MeterCollector(WorkflowTelemetry.MeterName);
        var host = await DrainedHostAsync();

        await using (var scope = host.CreateScope()) {
            await using var tx = await scope.Get<Elarion.Abstractions.Pipeline.IUnitOfWork>()
                .BeginAsync(Elarion.Abstractions.Pipeline.UnitOfWorkOptions.Default, Ct);
            (await scope.Get<IWorkflows>().StartAsync<CountedWorkflow, ScriptInput>(new ScriptInput(Tag()), "rolled:1", Ct))
                .Outcome.Should().Be(WorkflowStartOutcome.Started);
        }

        (await host.ValueAsync<long>($"SELECT count(*) FROM elarion_workflow_runs WHERE workflow = {_name}")).Should().Be(0);
        Of(meters, "elarion.workflows.runs.started").Should().BeEmpty();
    }

    [Fact]
    public async Task Spec0083_FR048_AStall_IsCountedOnce_ThoughTheRunStallsAgainForTheSameReason() {
        using var meters = new MeterCollector(WorkflowTelemetry.MeterName);
        var host = await RunningHostAsync(configure: services => {
            WorkflowTestRegistration.Add(services, Steps, drain: false);
            AddCounted(services);
        });
        var tag = Tag();
        WorkflowScripts.On(tag, static async (input, run) => {
            await run.StepAsync("backup", new ReadStep(input.Tag));
            await run.WaitAsync(CountedWorkflow.Approval, TimeSpan.FromDays(3));
            return Result.Success();
        });
        var start = await StartAsync(host, tag, "stack:1");
        await Wait.UntilAsync(async () => (await GetAsync(host, start.RunId))!.Steps.Count == 2);

        // A deployment that put a step before the recorded one: the run no longer fits its record.
        WorkflowScripts.On(tag, static async (input, run) => {
            await run.StepAsync("check", new ReadStep(input.Tag));
            await run.StepAsync("backup", new ReadStep(input.Tag));
            await run.WaitAsync(CountedWorkflow.Approval, TimeSpan.FromDays(3));
            return Result.Success();
        });
        await SignalAsync(host, "stack:1", new Approval(false));
        await Wait.UntilAsync(() => Sum(meters, "elarion.workflows.runs.stalled") == 1);
        await Wait.UntilAsync(async () => await host.DueAtAsync(start.RunId) is null);
        await SignalAsync(host, "stack:1", new Approval(false));
        await Wait.UntilAsync(() => Outcomes(meters, "elarion.workflows.advances").Count(static o => o == "stalled") == 2);

        Sum(meters, "elarion.workflows.runs.stalled").Should().Be(1, "a stall again for the same reason counts nothing");
        Of(meters, "elarion.workflows.runs.ended").Should().BeEmpty("a stalled run did not end");
    }

    [Fact]
    public async Task Spec0083_FR048_HostsThatShareAProcess_EachCountOnlyTheEndsOfItsOwnRuns() {
        using var meters = new MeterCollector(WorkflowTelemetry.MeterName);
        var other = "tel." + Guid.NewGuid().ToString("N");
        var tag = Tag();
        WorkflowScripts.On(tag, static (_, _) => ValueTask.FromResult(Result.Success()));
        // Each host runs a workflow, and a job named as the other host's workflow; a third host has no workflows and runs a
        // job named as the first host's workflow.
        var first = await HostAsync(configure: services => {
            WorkflowTestRegistration.Add(services, Steps);
            AddCounted(services);
            services.AddSingleton(PlainJobNamed(other));
        });
        var second = await HostAsync(configure: services => {
            WorkflowTestRegistration.Add(services, Steps);
            services.AddSingleton(WorkflowTestRegistration.Describe<CountedWorkflow>(other, []) with {
                Signals = [CountedWorkflow.Approval]
            });
            services.AddSingleton(PlainJobNamed(_name));
        });
        var plain = await HostAsync(configure: services => {
            services.AddElarionQueues(static options => options.RunWorker = false);
            services.AddSingleton(PlainJobNamed(_name));
        });

        await StartAsync(first, tag, "order:1");
        await using (var scope = second.CreateScope())
            await scope.Get<IWorkflows>().StartAsync<CountedWorkflow, ScriptInput>(new ScriptInput(tag), "order:1", Ct);
        await first.EnqueueAsync(new NamedPlainJob());
        await second.EnqueueAsync(new NamedPlainJob());
        await plain.EnqueueAsync(new NamedPlainJob());
        await DrainAsync(first);
        await DrainAsync(second);
        (await JobDrain.RunAsync(plain.Services)).Should().ContainSingle("the host without workflows ran its job");

        Outcomes(meters, "elarion.workflows.runs.ended").Should().Equal(["succeeded"],
            "the first host's run ended once; the jobs of its name on the other hosts are no runs");
        meters.Measurements.Where(m => m.InstrumentName == "elarion.workflows.runs.ended" && m.HasTag(WorkflowTelemetry.NameTag, other))
            .Select(static m => m.Tags[WorkflowTelemetry.OutcomeTag]).Should().Equal(["succeeded"],
                "the second host counted its own run, and not the first host's job of that name");
    }

    private Task<JobTestHost> DrainedHostAsync() {
        return HostAsync(configure: services => {
            services.AddSingleton<TimeProvider>(Clock);
            WorkflowTestRegistration.Add(services, Steps);
            AddCounted(services);
        });
    }

    private void AddCounted(IServiceCollection services) {
        services.AddSingleton(WorkflowTestRegistration.Describe<CountedWorkflow>(_name, []) with {
            Signals = [CountedWorkflow.Approval]
        });
    }

    // A job that runs, under a name of the test's choosing, and does nothing.
    private static JobDescriptor PlainJobNamed(string name) {
        return new JobDescriptor {
            Name = name,
            Module = "WorkflowTests",
            HandlerType = typeof(NamedPlainJob),
            CommandType = typeof(NamedPlainJob),
            RunsInTransaction = false,
            Serialize = static (_, _) => "{}",
            Deserialize = static (_, _) => new NamedPlainJob(),
            DispatchAsync = static (_, _, _) => ValueTask.FromResult<AppError?>(null)
        };
    }

    private static Activity Step(List<Activity> spans, string name) {
        return spans.Should().ContainSingle(a => Equals(a.GetTag(WorkflowTelemetry.StepTag), name)).Which;
    }

    private static async Task<WorkflowStart> StartAsync(JobTestHost host, string tag, string key) {
        await using var scope = host.CreateScope();
        return await scope.Get<IWorkflows>().StartAsync<CountedWorkflow, ScriptInput>(new ScriptInput(tag), key, Ct);
    }

    private static async Task SignalAsync(JobTestHost host, string key, Approval value) {
        await using var scope = host.CreateScope();
        (await scope.Get<IWorkflows>().SignalAsync(CountedWorkflow.Approval, key, value, Ct))
            .Should().Be(WorkflowSignalOutcome.Accepted);
    }

    private static async Task<WorkflowRunInfo?> GetAsync(JobTestHost host, Guid runId) {
        await using var scope = host.CreateScope();
        return await scope.Get<IWorkflows>().GetAsync(runId, Ct);
    }

    private static Task<IReadOnlyList<DrainReport>> DrainAsync(JobTestHost host) {
        return host.DrainDueAsync();
    }

    private List<MeterCollector.Measurement> Of(MeterCollector meters, string? instrument) {
        return meters.Measurements.Where(m => (instrument is null || m.InstrumentName == instrument)
                                              && m.HasTag(WorkflowTelemetry.NameTag, _name)).ToList();
    }

    private long Sum(MeterCollector meters, string instrument) {
        return Of(meters, instrument).Sum(static m => Convert.ToInt64(m.Value, CultureInfo.InvariantCulture));
    }

    private List<string?> Outcomes(MeterCollector meters, string instrument) {
        return [.. Of(meters, instrument).Select(static m => m.Tags[WorkflowTelemetry.OutcomeTag] as string)];
    }
}

/// <summary>
/// Without a listener (FR-048): the instrumentation of an advance and its steps allocates nothing. Runs alone, after the
/// tests that run in parallel, whose collectors would switch the instruments on.
/// </summary>
[Collection(nameof(JobTelemetryWithoutListeners))]
public sealed class WorkflowTelemetryListenerTests {
    [Fact]
    public void Spec0083_FR048_WithoutAListener_TheInstrumentationAllocatesNothing() {
        WorkflowTelemetry.Source.HasListeners().Should().BeFalse("no test of the process listens now");
        WorkflowTelemetry.Advances.Enabled.Should().BeFalse();
        var runId = Guid.CreateVersion7();
        const int operations = 10_000;
        Run(runId, 100);

        var before = GC.GetAllocatedBytesForCurrentThread();
        Run(runId, operations);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        ((double)allocated / operations).Should().BeLessThan(1);

        static void Run(Guid runId, int times) {
            for (var i = 0; i < times; i++) {
                using var advance = WorkflowTelemetry.StartAdvance("test.plain", runId, 1, null);
                var step = WorkflowTelemetry.StartStep(WorkflowTelemetry.StepKind, "test.plain", runId, "charge", 1);
                WorkflowTelemetry.EndStep(step, WorkflowTelemetry.StepKind, "test.plain", WorkflowTelemetry.Succeeded, null);
                WorkflowTelemetry.EndAdvance(advance, "test.plain", WorkflowTelemetry.Waiting, null);
                WorkflowTelemetry.RecordStarted("test.plain");
                WorkflowTelemetry.RecordStalled("test.plain");
                WorkflowTelemetry.RecordEnded("test.plain", WorkflowTelemetry.Succeeded);
            }
        }
    }
}
