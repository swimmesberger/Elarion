using System.Text.Json;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Workflows;
using Elarion.Jobs;
using Elarion.Tests.Jobs;
using Elarion.Workflows;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Elarion.Tests.Workflows;

/// <summary>Stalled runs and <c>workflows check</c> (spec 0083, FR-030 to FR-034) on PostgreSQL. Skips when Docker is unavailable.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlWorkflowStallTests(PostgreSqlJobStoreFixture fixture)
    : WorkflowStallTests(fixture), IClassFixture<PostgreSqlJobStoreFixture>;

/// <summary>Stalled runs and <c>workflows check</c> (spec 0083, FR-030 to FR-034) on SQLite.</summary>
public sealed class SqliteWorkflowStallTests(SqliteJobStoreFixture fixture)
    : WorkflowStallTests(fixture), IClassFixture<SqliteJobStoreFixture>;

/// <summary>
/// A deployment while runs are in flight (spec 0083, FR-030 to FR-034, SC-004): a run whose recorded steps no longer fit
/// the code stalls instead of failing, waits without a busy loop, and goes on by itself when a node of a build that fits
/// starts; <c>workflows check</c> replays every open run against the build and lists the runs that would stall, changing
/// nothing. A node is one build of the application: its build identity is a version, and the scripted workflow runs the
/// method scripted for that version. The stall tests run real workers; the check tests advance runs on the test support's
/// drain and change the scripted method between the advance and the check, as a deployment changes the code.
/// </summary>
public abstract class WorkflowStallTests(IJobStoreFixture fixture) : JobStoreTestBase(fixture) {
    private const string StallWarning = "stalled: its code no longer fits its record";

    private StepScript Steps { get; } = new();

    // A deployment while runs are in flight (P2)

    [Fact]
    public async Task Spec0083_FR030_AStepPutBeforeARecordedStep_StallsTheRun_NamingBoth_AndItDoesNotFailNorUndo() {
        var tag = Tag();
        var (_, v2, runId) = await StalledAsync(tag, "backup", "check", "deploy");

        var run = await GetAsync(v2, runId);
        run!.State.Should().Be(WorkflowRunState.Stalled);
        run.StallReason.Should().Contain("'check'").And.Contain("'deploy'");
        run.StalledAt.Should().NotBeNull();
        run.Error.Should().BeNull("a stalled run did not fail");
        run.Steps.Select(static s => s.Name).Should().Equal(["backup", "deploy", "@signal:approval#1"],
            "nothing was recorded for the new step");
        (await v2.DueAtAsync(runId)).Should().BeNull("a stalled run is due at no time: no busy loop");
        Steps.CallsOf(tag).Select(static c => c.Number).Should().Equal([1, 2], "the new step ran nowhere");
        Steps.CallsOf(tag + "-undo").Should().BeEmpty("a stalled run runs no undo");
        v2.Logs.Entries.Count(static e => e.Level == LogLevel.Warning && e.Message.Contains(StallWarning))
            .Should().Be(1, "the stall is logged once at warning, naming the steps");
        v2.Logs.Has(LogLevel.Warning, runId.ToString()).Should().BeTrue();
    }

    [Fact]
    public async Task Spec0083_FR030_ARenamedStep_StallsTheRun_NamingTheNewAndTheRecordedName() {
        var tag = Tag();
        var (_, v2, runId) = await StalledAsync(tag, "snapshot", "deploy");

        var run = await GetAsync(v2, runId);
        run!.State.Should().Be(WorkflowRunState.Stalled);
        run.StallReason.Should().Contain("'snapshot'").And.Contain("'backup'");
        Steps.CallsOf(tag).Select(static c => c.Number).Should().Equal([1, 2]);
    }

    [Fact]
    public async Task Spec0083_FR031_ARecordedAnswerTheCodeCanNoLongerRead_StallsTheRun() {
        var tag = Tag();
        WorkflowScripts.On(tag + "@v1", Deploy(tag, "backup", "deploy"));
        var v1 = await NodeAsync("v1");
        var start = await StartAsync(v1, tag, "stack:7");
        await WaitForRunAsync(v1, start.RunId, static r => r.Steps.Count == 3);
        // As a deployment that changed the answer's type leaves the stored answer: it no longer reads.
        await v1.ExecuteAsync(
            $"UPDATE elarion_workflow_steps SET answer = {"[]"} WHERE run_id = {start.RunId} AND name = {"backup"}");

        await DueNowAsync(v1, start.RunId);
        var run = await WaitForRunAsync(v1, start.RunId, static r => r.State == WorkflowRunState.Stalled);

        run.StallReason.Should().Contain("'backup'").And.Contain($"Cannot be read as '{typeof(StepValue).FullName}'");
        run.Error.Should().BeNull();
        (await v1.DueAtAsync(start.RunId)).Should().BeNull("a stalled run has no message");
        Steps.CallsOf(tag + "-undo").Should().BeEmpty();
    }

    [Fact]
    public async Task Spec0161_FR032_ARunWhoseInputABuildCannotRead_Stalls_AndGoesOnOnANodeOfABuildThatCan() {
        var tag = Tag();
        WorkflowScripts.On(tag + "@v1", Deploy(tag, "backup", "deploy"));
        WorkflowScripts.On(tag + "@v2", Deploy(tag, "backup", "deploy"));
        var v1 = await NodeAsync("v1", configure: static services => {
            var known = services.Single(static service => service.ImplementationInstance is WorkflowDescriptor { Name: WorkflowTestRegistration.Scripted });
            services.Remove(known);
            services.AddSingleton((WorkflowDescriptor)known.ImplementationInstance! with {
                DeserializeInput = static (_, _) => throw new JsonException("The value 'archive' is not one of its values.")
            });
        });
        var start = await StartAsync(v1, tag, "stack:7");

        var run = await WaitForRunAsync(v1, start.RunId, static r => r.State != WorkflowRunState.Running);

        run.State.Should().Be(WorkflowRunState.Stalled, "a node of another build may read it");
        run.StallReason.Should().Contain($"cannot read the stored input of the run {run.Id}: Cannot be read as '{typeof(ScriptInput).FullName}'.")
            .And.NotContain("archive", "the reason is logged, and has nothing of the input");
        run.Error.Should().BeNull();
        run.Steps.Should().BeEmpty();
        (await v1.DueAtAsync(start.RunId)).Should().BeNull("a stalled run has no message");
        await v1.StopWorkerAsync();

        var v2 = await NodeAsync("v2", v1);
        // The steps are written as the method runs, and the stall is cleared when the advance ends.
        var goneOn = await WaitForRunAsync(v2, start.RunId, static r => r.State == WorkflowRunState.Running && r.Steps.Count == 3);
        goneOn.StallReason.Should().BeNull();
        Steps.CallsOf(tag).Select(static c => c.Number).Should().Equal([1, 2]);
    }

    [Fact]
    public async Task Spec0083_FR032_AStalledRun_GoesOnByItself_WhenANodeOfABuildThatFitsStarts() {
        var tag = Tag();
        var (v1, v2, runId) = await StalledAsync(tag, "backup", "check", "deploy");
        await v2.StopWorkerAsync();
        WorkflowScripts.On(tag + "@v3", Deploy(tag, "backup", "deploy"));

        // A new node, with nothing of the run in memory: its start makes the stalled run due, and its code fits.
        var v3 = await NodeAsync("v3", v1);
        var goneOn = await WaitForRunAsync(v3, runId,
            static r => r.State == WorkflowRunState.Running && r.Advances >= 3);

        goneOn.StallReason.Should().BeNull();
        goneOn.StalledAt.Should().BeNull();
        (await v3.ValueAsync<long>(
                $"SELECT count(*) FROM elarion_workflow_runs WHERE id = {runId} AND stalled_on_utc IS NULL AND stall_reason IS NULL AND stall_build IS NULL"))
            .Should().Be(1, "the fitting advance cleared the stall");
        await SignalAsync(v3, "stack:7");
        var ended = await WaitForRunAsync(v3, runId, static r => r.State != WorkflowRunState.Running);
        ended.State.Should().Be(WorkflowRunState.Succeeded);
        ended.Steps.Select(static s => s.Name).Should().Equal(["backup", "deploy", "@signal:approval#1", "finish"]);
        Steps.CallsOf(tag).Select(static c => c.Number).Should().Equal([1, 2], "the recorded steps ran once");
        Steps.CallsOf(tag + "-undo").Should().BeEmpty();
    }

    [Fact]
    public async Task Spec0083_FR032_AStalledRun_GoesOn_WhenOnlyTheAssemblyOfItsStepsHandlerAndAnswerChanged() {
        var tag = Tag();
        WorkflowScripts.On(tag + "@v1", Deploy(tag, "backup", "deploy"));
        WorkflowScripts.On(tag + "@v2", Deploy(tag, "backup", "check", "deploy"));
        WorkflowScripts.On(tag + "@v3", Deploy(tag, "backup", "deploy"));
        var v1 = await NodeAsync("v1");
        var start = await StartAsync(v1, tag, "stack:7");
        await WaitForRunAsync(v1, start.RunId, static r => r.Steps.Count == 3);
        await v1.StopWorkerAsync();
        // v2 and v3 differ only in the module assembly that holds the step's handler and its answer: the entry assembly,
        // the workflow's and every other assembly are the same.
        var v2 = await ModuleNodeAsync("v2", v1, handlerAssemblyVersion: "a");
        await DueNowAsync(v1, start.RunId);
        await WaitForRunAsync(v2, start.RunId, static r => r.State == WorkflowRunState.Stalled);
        await v2.StopWorkerAsync();

        var v3 = await ModuleNodeAsync("v3", v1, handlerAssemblyVersion: "b");
        var goneOn = await WaitForRunAsync(v3, start.RunId,
            static r => r.State == WorkflowRunState.Running && r.StallReason is null);

        goneOn.Steps.Select(static s => s.Name).Should().Equal(["backup", "deploy", "@signal:approval#1"]);
        Steps.CallsOf(tag).Select(static c => c.Number).Should().Equal([1, 2]);
    }

    [Fact]
    public async Task Spec0083_FR032_ANodeOfTheBuildThatStalledARun_DoesNotTryItAgainAndAgain_AndAWakeUpStallsItQuietly() {
        var tag = Tag();
        var (v1, v2, runId) = await StalledAsync(tag, "backup", "check", "deploy");
        var stalled = await GetAsync(v2, runId);
        var advances = stalled!.Advances;

        // Another node of the same build starts: its start finds the run stalled by its own build and leaves it.
        var again = await NodeAsync("v2", v1);
        await again.Services.GetRequiredService<WorkflowUpkeep>().RunAsync(Ct);

        (await again.DueAtAsync(runId)).Should().BeNull("a run without a message costs nothing");
        (await GetAsync(v2, runId))!.Advances.Should().Be(advances, "no node of the build that stalled the run tried it");
        (await GetAsync(v2, runId))!.State.Should().Be(WorkflowRunState.Stalled);

        // A signal wakes the run; the old code stalls it again for the same reason, and stops, without a second warning.
        await SignalAsync(v2, "stack:7");
        await Wait.UntilAsync(async () => (await GetAsync(v2, runId))!.Advances == advances + 1 && await v2.DueAtAsync(runId) is null);
        var restalled = await GetAsync(v2, runId);
        restalled!.State.Should().Be(WorkflowRunState.Stalled);
        restalled.StalledAt.Should().Be(stalled.StalledAt, "the run stalls still, since the first time, for one reason");
        v2.Logs.Entries.Concat(again.Logs.Entries)
            .Count(static e => e.Level == LogLevel.Warning && e.Message.Contains(StallWarning))
            .Should().Be(1, "a stall for the same reason logs at debug only");
        (await v2.ValueAsync<long>($"SELECT count(*) FROM elarion_workflow_signals WHERE run_id = {runId}"))
            .Should().Be(1, "the signal is kept for code that fits");
    }

    // workflows check (FR-033, FR-034)

    [Fact]
    public async Task Spec0083_FR033_FR034_TheCheck_ListsTheRunsThatWouldStall_AndTheUnknownNames_AndExitsWith1() {
        var (host, services) = await CheckHostAsync();
        var inserted = Tag();
        var fits = Tag();
        var unreadable = Tag();
        var renamed = Tag();
        WorkflowScripts.On(inserted, Deploy(inserted, "backup", "deploy"));
        WorkflowScripts.On(fits, Deploy(fits, "backup", "deploy"));
        WorkflowScripts.On(unreadable, Deploy(unreadable, "backup", "deploy"));
        WorkflowScripts.On(renamed, static async (_, run) => {
            await run.DelayAsync(TimeSpan.FromDays(30));
            return Result.Success();
        });
        var a = await StartAsync(host, inserted, "a");
        await StartAsync(host, fits, "b");
        var c = await StartAsync(host, unreadable, "c");
        var d = await StartAsync<RenamedWorkflow>(host, renamed, "d");
        await DrainAsync(host);
        // A run stored under the workflow's former name, and an open run of a workflow the build does not know.
        await host.ExecuteAsync(
            $"UPDATE elarion_workflow_runs SET workflow = {WorkflowTestRegistration.RenamedFormer} WHERE id = {d.RunId}");
        await StoreUnknownRunAsync(host, "test.gone");
        await host.ExecuteAsync(
            $"UPDATE elarion_workflow_steps SET answer = {"[]"} WHERE run_id = {c.RunId} AND name = {"backup"}");
        // The new build puts a step between the two the run has done.
        WorkflowScripts.On(inserted, Deploy(inserted, "backup", "check", "deploy"));

        var (exitCode, output, error) = await CheckAsync(services, "check");

        exitCode.Should().Be(1, output);
        error.Should().BeEmpty();
        output.Should().MatchRegex(
            @"(?m)^workflow\s+key\s+run\s+cause\s+step\s+recorded\s+asked\s+stalled since$");
        output.Should().MatchRegex($@"(?m)^test\.scripted\s+a\s+{a.RunId}\s+steps differ\s+2\s+deploy\s+check\s+-$");
        output.Should().MatchRegex($@"(?m)^test\.scripted\s+c\s+{c.RunId}\s+answer unreadable\s+1\s+backup\s+-\s+-$");
        output.Should().NotMatchRegex(@"(?m)^test\.scripted\s+b\s", "a run that fits is not listed");
        output.Should().NotContain(d.RunId.ToString(), "a run under a former name is the workflow's, and fits");
        output.Should().Contain("2 runs of 4 open would stall with this build");
        output.Should().MatchRegex(@"(?m)^unknown workflow\s+open\s+ended$");
        output.Should().MatchRegex(@"(?m)^test\.gone\s+1\s+0$");
        output.Should().NotContain(WorkflowTestRegistration.RenamedFormer, "a former name is known");
        output.Should().Contain("Runs of workflows this build does not know are open: test.gone.");
        Steps.CallsOf(inserted).Select(static call => call.Number).Should().Equal([1, 2], "the check sent no step");
    }

    [Fact]
    public async Task Spec0083_FR033_WhenEveryOpenRunFits_TheCheckListsNothing_AndExitsWith0() {
        var (host, services) = await CheckHostAsync();
        var tag = Tag();
        WorkflowScripts.On(tag, Deploy(tag, "backup", "deploy"));
        await StartAsync(host, tag, "a");
        await StartAsync(host, tag, "b");
        await DrainAsync(host);
        // A step after everything the runs have done fits them, as a changed handler does.
        WorkflowScripts.On(tag, async (_, run) => {
            await run.StepAsync("backup", new WriteStep(tag, 1));
            await run.StepAsync("deploy", new WriteStep(tag, 2));
            await run.WaitAsync(ScriptedWorkflow.Approval, TimeSpan.FromDays(30));
            await run.StepAsync("verify", new ReadStep(tag + "-verify"));
            return Result.Success();
        });

        var (exitCode, output, _) = await CheckAsync(services, "check");

        exitCode.Should().Be(0, output);
        output.Should().Contain("Every open run fits this build (2 runs replayed).");
        output.Should().NotContain("unknown workflow");
    }

    [Fact]
    public async Task Spec0083_FR033_TheCheck_WritesNothing_AndSendsNoStep() {
        var (host, services) = await CheckHostAsync();
        var tag = Tag();
        WorkflowScripts.On(tag, Deploy(tag, "backup", "deploy"));
        var stalls = await StartAsync(host, tag, "a");
        await DrainAsync(host);
        await SignalAsync(host, "a");
        WorkflowScripts.On(tag, Deploy(tag, "backup", "check", "deploy"));
        var before = await SnapshotAsync(host);
        var calls = Steps.Calls.Count;

        var (exitCode, output, _) = await CheckAsync(services, "check");
        var json = await CheckAsync(services, "check", "--json");

        exitCode.Should().Be(1, output);
        json.ExitCode.Should().Be(1);
        output.Should().Contain(stalls.RunId.ToString());
        (await SnapshotAsync(host)).Should().Be(before, "the check changed no message, run, record or signal");
        Steps.Calls.Count.Should().Be(calls, "the check sent no step, also where the record ends");
        (await GetAsync(host, stalls.RunId))!.State.Should().Be(WorkflowRunState.Running);
    }

    [Fact]
    public async Task Spec0083_FR034_Json_IsOneDocumentOnTheOutput_WithTheRunsAndTheUnknownNames() {
        var (host, services) = await CheckHostAsync();
        var tag = Tag();
        WorkflowScripts.On(tag, Deploy(tag, "backup", "deploy"));
        var a = await StartAsync(host, tag, "a");
        await DrainAsync(host);
        await StoreUnknownRunAsync(host, "test.gone", state: "succeeded");
        WorkflowScripts.On(tag, Deploy(tag, "backup", "check", "deploy"));

        var (exitCode, output, error) = await CheckAsync(services, "check", "--json");

        exitCode.Should().Be(1, output);
        error.Should().BeEmpty();
        using var document = JsonDocument.Parse(output);
        var root = document.RootElement;
        root.GetProperty("runsListed").GetInt32().Should().Be(1);
        root.GetProperty("unknownWorkflowsOpen").GetBoolean().Should().BeFalse("the unknown name has only ended runs");
        root.GetProperty("storesWithProblems").GetBoolean().Should().BeFalse();
        var store = root.GetProperty("stores").EnumerateArray().Should().ContainSingle().Subject;
        store.GetProperty("kind").GetString().Should().Be("Database", "enums by name");
        store.GetProperty("tenantId").ValueKind.Should().Be(JsonValueKind.Null);
        store.GetProperty("openRuns").GetInt64().Should().Be(1);
        var run = store.GetProperty("runs").EnumerateArray().Should().ContainSingle().Subject;
        run.GetProperty("workflow").GetString().Should().Be(WorkflowTestRegistration.Scripted);
        run.GetProperty("key").GetString().Should().Be("a");
        run.GetProperty("runId").GetGuid().Should().Be(a.RunId);
        run.GetProperty("cause").GetString().Should().Be("StepsDiffer");
        run.GetProperty("position").GetInt32().Should().Be(2);
        run.GetProperty("recorded").GetString().Should().Be("deploy");
        run.GetProperty("asked").GetString().Should().Be("check");
        run.GetProperty("reason").GetString().Should().Contain("'check'").And.Contain("'deploy'");
        run.GetProperty("stalledAt").ValueKind.Should().Be(JsonValueKind.Null);
        var unknown = store.GetProperty("unknownWorkflows").EnumerateArray().Should().ContainSingle().Subject;
        unknown.GetProperty("name").GetString().Should().Be("test.gone");
        unknown.GetProperty("open").GetInt64().Should().Be(0);
        unknown.GetProperty("ended").GetInt64().Should().Be(1);
    }

    [Fact]
    public async Task Spec0083_FR034_OnAHostWithOneDatabase_TheTenantOptions_AreAUsageError() {
        var (_, services) = await CheckHostAsync();

        var tenant = await CheckAsync(services, "check", "--tenant", "acme");
        var json = await CheckAsync(services, "check", "--json", "--all-tenants");
        var unknown = await CheckAsync(services, "check", "--catalog");

        tenant.ExitCode.Should().Be(2);
        tenant.Output.Should().Contain("workflows check --tenant acme acts on a store per tenant; this host keeps one database.");
        json.ExitCode.Should().Be(2);
        json.Output.Should().BeEmpty("a JSON run writes nothing but the document on the output");
        json.Error.Should().Contain("this host keeps one database");
        unknown.ExitCode.Should().Be(2);
        unknown.Output.Should().Contain("does not take --catalog");
    }

    // Runs started on a node of v1 record the steps of its method and wait for the approval; a node of v2 replays the run
    // with the steps v2Steps, and stalls it.
    private async Task<(JobTestHost V1, JobTestHost V2, Guid RunId)> StalledAsync(string tag, params string[] v2Steps) {
        WorkflowScripts.On(tag + "@v1", Deploy(tag, "backup", "deploy"));
        WorkflowScripts.On(tag + "@v2", Deploy(tag, v2Steps));
        var v1 = await NodeAsync("v1");
        var start = await StartAsync(v1, tag, "stack:7");
        await WaitForRunAsync(v1, start.RunId, static r => r.Steps.Count == 3);
        await v1.StopWorkerAsync();

        var v2 = await NodeAsync("v2", v1);
        // The run's next advance, on the node of the new build; a signal or a retry would make it due as well.
        await DueNowAsync(v1, start.RunId);
        await WaitForRunAsync(v2, start.RunId, static r => r.State == WorkflowRunState.Stalled);
        (await v2.DueAtAsync(start.RunId)).Should().BeNull("a stalled run has no message");
        return (v1, v2, start.RunId);
    }

    // The method of one version: a step per name, each with an undo, then a wait for the approval and a last step.
    private static Func<ScriptInput, IWorkflowRun, ValueTask<Result>> Deploy(string tag, params string[] steps) {
        return async (_, run) => {
            for (var i = 0; i < steps.Length; i++) {
                var step = await run.StepAsync(steps[i], new WriteStep(tag, i + 1),
                    undo: r => new ReadStep(tag + "-undo", r?.Number ?? -1));
                if (!step.IsSuccess) return step.Error;
            }

            await run.WaitAsync(ScriptedWorkflow.Approval, TimeSpan.FromDays(30));
            var finish = await run.StepAsync("finish", new ReadStep(tag + "-finish"));
            return finish.IsSuccess ? Result.Success() : finish.Error;
        };
    }

    // A node of one build, its worker started; on its own database, or on another node's.
    private async Task<JobTestHost> NodeAsync(string version, JobTestHost? peerOf = null, Action<IServiceCollection>? configure = null) {
        void Configure(IServiceCollection services) {
            WorkflowTestRegistration.Add(services, Steps, drain: false, version: version);
            configure?.Invoke(services);
        }

        var node = peerOf is null ? await HostAsync(configure: Configure) : Peer(peerOf, Configure);
        await node.StartWorkerAsync();
        return node;
    }

    // A node whose module registers a handler in another assembly (Elarion.Blobs stands in for the module's) answering a
    // type of a third; its build is the real one, but for the version of the handler's assembly.
    private async Task<JobTestHost> ModuleNodeAsync(string version, JobTestHost peerOf, string handlerAssemblyVersion) {
        var handlerAssembly = typeof(Elarion.Blobs.UploadPolicy).Assembly;
        var node = Peer(peerOf, services => {
            WorkflowTestRegistration.Add(services, Steps, drain: false, version: version);
            services.Add(ServiceDescriptor.KeyedSingleton<HandlerMetadata>(typeof(Elarion.WebPush.WebPushMessage), new HandlerMetadata(
                typeof(Elarion.Blobs.UploadPolicy), typeof(Elarion.WebPush.WebPushMessage),
                typeof(Result<Elarion.Devices.HmacChallengeVerifier>))));
            services.AddSingleton(sp => WorkflowBuild.Of(WorkflowBuild.AssembliesOf(sp), assembly =>
                assembly == handlerAssembly
                    ? handlerAssemblyVersion
                    : assembly.ManifestModule.ModuleVersionId.ToString("N")));
        });
        await node.StartWorkerAsync();
        return node;
    }

    // A node whose runs advance on the test support's drain, with the registrations the command builds its provider from.
    private async Task<(JobTestHost Host, IServiceCollection Services)> CheckHostAsync() {
        IServiceCollection? registrations = null;
        var host = await HostAsync(configure: services => {
            WorkflowTestRegistration.Add(services, Steps);
            registrations = services;
        });
        return (host, registrations!);
    }

    private static Task<WorkflowStart> StartAsync(JobTestHost host, string tag, string key) {
        return StartAsync<ScriptedWorkflow>(host, tag, key);
    }

    private static async Task<WorkflowStart> StartAsync<TWorkflow>(JobTestHost host, string tag, string key)
        where TWorkflow : class, IWorkflow<ScriptInput> {
        await using var scope = host.CreateScope();
        return await scope.Get<IWorkflows>().StartAsync<TWorkflow, ScriptInput>(new ScriptInput(tag), key, Ct);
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

    private static async Task<WorkflowRunInfo> WaitForRunAsync(JobTestHost host, Guid runId, Func<WorkflowRunInfo, bool> until) {
        WorkflowRunInfo? last = null;
        await Wait.UntilAsync(async () => (last = await GetAsync(host, runId)) is { } run && until(run), null,
            () => $"run {runId} is {last?.State} after {last?.Advances} advance(s) with {last?.Steps.Count} record(s), "
                  + $"error {last?.Error?.Message}, stall {last?.StallReason}");
        return last!;
    }

    private static async Task DrainAsync(JobTestHost host) {
        await host.DrainDueAsync();
    }

    private static Task DueNowAsync(JobTestHost host, Guid runId) => host.MakeDueAsync(runId);

    // A run of a workflow name no composed workflow has, as a former version of the application left it.
    private static async Task StoreUnknownRunAsync(JobTestHost host, string workflow, string state = "running") {
        var id = Guid.CreateVersion7();
        var now = DateTimeOffset.UtcNow;
        DateTimeOffset? ended = state == "running" ? null : now;
        await host.ExecuteAsync(
            $"""
             INSERT INTO elarion_workflow_runs (id, tenant_id, workflow, run_key, latest, started_on_utc, input, state, advances,
                 undoing, undo_incomplete, ended_on_utc)
             VALUES ({id}, {""}, {workflow}, {"gone:1"}, {true}, {now}, {"{}"}, {state}, 0, {false}, {false}, {ended})
             """);
    }

    private static async Task<string> SnapshotAsync(JobTestHost host) {
        var messages = await host.ValueAsync<long>($"SELECT count(*) FROM elarion_queue_messages WHERE state = {"waiting"}");
        var attempts = await host.ValueAsync<long>($"SELECT coalesce(sum(attempt), 0) FROM elarion_queue_messages");
        var dueNow = await host.ValueAsync<long>(
            $"SELECT count(*) FROM elarion_queue_messages WHERE due_on_utc <= {DateTimeOffset.UtcNow.AddMinutes(1)}");
        var advances = await host.ValueAsync<long>($"SELECT coalesce(sum(advances), 0) FROM elarion_workflow_runs");
        var runs = await host.ValueAsync<long>(
            $"SELECT count(*) FROM elarion_workflow_runs WHERE stalled_on_utc IS NULL AND latest");
        var records = await host.ValueAsync<long>($"SELECT count(*) FROM elarion_workflow_steps");
        var waitingRecords = await host.ValueAsync<long>(
            $"SELECT count(*) FROM elarion_workflow_steps WHERE state = {"waiting"}");
        var signals = await host.ValueAsync<long>($"SELECT count(*) FROM elarion_workflow_signals");
        var workers = await host.ValueAsync<long>($"SELECT count(*) FROM elarion_queue_workers");
        return $"messages {messages} attempts {attempts} due {dueNow} advances {advances} runs {runs} records {records} "
               + $"waiting records {waitingRecords} signals {signals} workers {workers}";
    }

    /// <summary>Runs <c>workflows &lt;args&gt;</c> with the command the registrations hold, as the command line finds it.</summary>
    internal static async Task<(int ExitCode, string Output, string Error)> CheckAsync(IServiceCollection services,
        params string[] args) {
        var command = services
            .Where(static descriptor => descriptor.ServiceType == typeof(IElarionCommand))
            .Select(static descriptor => descriptor.ImplementationInstance)
            .OfType<IElarionCommand>()
            .Single(static command => command.Groups.Contains("workflows"));
        var output = new StringWriter();
        var error = new StringWriter();
        var exitCode = await command.RunAsync(new ElarionCommandContext {
            Services = services,
            Configuration = new ConfigurationBuilder().Build(),
            Environment = new JobStatusCommandTests.CommandEnvironment(),
            Arguments = ["workflows", .. args],
            Output = output,
            Error = error
        }, Ct);
        return (exitCode, output.ToString(), error.ToString());
    }
}
