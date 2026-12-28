using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Workflows;
using Elarion.Queues;
using Elarion.Sql;
using Elarion.Tests.Jobs;
using Elarion.Workflows;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.Workflows;

/// <summary>The upkeep and the last attempts of runs on SQLite.</summary>
public sealed class SqliteWorkflowUpkeepTests(SqliteJobStoreFixture fixture)
    : WorkflowUpkeepTests(fixture), IClassFixture<SqliteJobStoreFixture>;

/// <summary>The upkeep and the last attempts of runs on PostgreSQL. Skips when Docker is unavailable.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlWorkflowUpkeepTests(PostgreSqlJobStoreFixture fixture)
    : WorkflowUpkeepTests(fixture), IClassFixture<PostgreSqlJobStoreFixture>;

/// <summary>
/// How runs leave the store, and what ends one whose advances cannot go on (spec 0083, FR-029, FR-050): an ended run is
/// deleted after its retention, and the run of an advance that failed for the last time, or whose workers died again and
/// again, ends as failed and leaves no message.
/// </summary>
public abstract class WorkflowUpkeepTests(IJobStoreFixture fixture) : JobStoreTestBase(fixture) {
    private static readonly DateTimeOffset Start = new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);

    private StepScript Steps { get; } = new();

    private FakeTimeProvider Clock { get; } = new(Start);

    [Fact]
    public async Task Spec0083_FR050_AnEndedRun_IsDeletedWithItsSteps_AfterItsRetention_AndAnOpenOneStays() {
        var host = await DrainedHostAsync();
        var (succeeds, fails, waits) = (Tag(), Tag(), Tag());
        WorkflowScripts.On(succeeds, static async (input, run) => {
            await run.StepAsync("only", new ReadStep(input.Tag));
            return Result.Success();
        });
        WorkflowScripts.On(fails, static (_, _) => ValueTask.FromResult<Result>(AppError.BusinessRule("Not today.")));
        WorkflowScripts.On(waits, static async (_, run) => {
            await run.WaitAsync(ScriptedWorkflow.Approval, TimeSpan.FromDays(400));
            return Result.Success();
        });
        var succeeded = await StartAsync(host, succeeds);
        var failed = await StartAsync(host, fails);
        var open = await StartAsync(host, waits);
        await host.DrainDueAsync();

        Clock.Advance(TimeSpan.FromDays(7) - TimeSpan.FromMinutes(1));
        await UpkeepAsync(host);
        (await GetAsync(host, succeeded)).Should().NotBeNull("its seven days have not passed");
        Clock.Advance(TimeSpan.FromMinutes(2));
        await UpkeepAsync(host);

        (await GetAsync(host, succeeded)).Should().BeNull();
        (await host.ValueAsync<long>($"SELECT count(*) FROM elarion_workflow_steps WHERE run_id = {succeeded}")).Should().Be(0);
        (await GetAsync(host, failed)).Should().NotBeNull("a failed run is kept for ninety days");
        Clock.Advance(TimeSpan.FromDays(84));
        await UpkeepAsync(host);
        (await GetAsync(host, failed)).Should().BeNull();
        (await GetAsync(host, open))!.State.Should().Be(WorkflowRunState.Running);
    }

    [Fact]
    public async Task Spec0083_FR029_AnAdvanceThatFailsForTheLastTime_EndsTheRun_AndLeavesNoMessage() {
        var host = await DrainedHostAsync();
        var tag = Tag();
        WorkflowScripts.On(tag, static (_, _) => throw new InvalidOperationException("A bug."));
        var runId = await StartAsync(host, tag);

        for (var attempt = 1; attempt <= WorkflowCatalog.MaxAttempts; attempt++) {
            (await GetAsync(host, runId))!.State.Should().Be(WorkflowRunState.Running, $"attempt {attempt} is not made yet");
            await host.DrainDueAsync();
            Clock.Advance(TimeSpan.FromHours(1));
        }

        var run = await GetAsync(host, runId);
        run!.State.Should().Be(WorkflowRunState.Failed);
        run.Error!.Message.Should().Contain("A bug.");
        run.Advances.Should().Be(WorkflowCatalog.MaxAttempts);
        (await MessagesAsync(host)).Should().Be(0, "the run says that it failed; no dead message repeats it");
    }

    [Fact]
    public async Task Spec0083_FR029_ARunWhoseWorkersDiedAgainAndAgain_EndsAsFailed() {
        var host = await HostAsync(configure: services => WorkflowTestRegistration.Add(services, Steps, drain: false));
        var tag = Tag();
        WorkflowScripts.On(tag, static (_, _) => ValueTask.FromResult(Result.Success()));
        var runId = await StartAsync(host, tag);
        // As the third node that died in the run's advance left it.
        var worker = Guid.CreateVersion7();
        await host.ExecuteAsync(
            $"INSERT INTO elarion_queue_workers (id, node, lease_until) VALUES ({worker}, {"gone"}, {DateTimeOffset.UtcNow.AddMinutes(-1)})");
        await host.ExecuteAsync(
            $"UPDATE elarion_queue_messages SET state = {"running"}, attempt = 3, losses = 2, worker_id = {worker} WHERE key = {runId.ToString("D")}");

        await host.StartWorkerAsync();
        await Wait.UntilAsync(async () => (await GetAsync(host, runId))!.State != WorkflowRunState.Running);

        var run = await GetAsync(host, runId);
        run!.State.Should().Be(WorkflowRunState.Failed);
        run.Error!.Code.Should().Be("workflow.worker_lost");
        run.Advances.Should().Be(0, "no worker tried the run again");
        (await MessagesAsync(host)).Should().Be(0);
    }

    [Fact]
    public async Task Spec0083_FR013_AStepThatAsksToBeTriedLater_LetsTheRunWaitThatLong_AndUsesNoAttempt() {
        var host = await DrainedHostAsync();
        var tag = Tag();
        var limited = true;
        Steps.On(tag, call => Task.FromResult(limited
            ? Result<StepValue>.Failure(AppError.RetryAfter(TimeSpan.FromHours(2), "The service has a limit."))
            : Result<StepValue>.Success(new StepValue(call.Tag, 1))));
        WorkflowScripts.On(tag, static async (input, run) => {
            var step = await run.StepAsync("call", new ReadStep(input.Tag));
            return step.IsSuccess ? Result.Success() : step.Error;
        });
        var runId = await StartAsync(host, tag);

        await host.DrainDueAsync();

        (await host.DueAtAsync(runId)).Should().Be(Start.AddHours(2));
        (await host.ValueAsync<int>($"SELECT attempt FROM elarion_queue_messages WHERE key = {runId.ToString("D")}")).Should().Be(0);
        (await GetAsync(host, runId))!.State.Should().Be(WorkflowRunState.Running);
        limited = false;
        Clock.Advance(TimeSpan.FromHours(2));
        await host.DrainDueAsync();
        (await GetAsync(host, runId))!.State.Should().Be(WorkflowRunState.Succeeded);
    }

    [Fact]
    public async Task Spec0161_FR032_ARunThatAnotherBuildStalled_IsDueAgainAfterAMinute_WhileTheNodeRuns() {
        var host = await DrainedHostAsync();
        var tag = Tag();
        WorkflowScripts.On(tag, static async (_, run) => {
            await run.WaitAsync(ScriptedWorkflow.Approval, TimeSpan.FromDays(400));
            return Result.Success();
        });
        var runId = await StartAsync(host, tag);
        await host.DrainDueAsync();
        await StalledByAnotherBuildAsync();
        var upkeep = host.Services.GetRequiredService<WorkflowUpkeep>();

        await upkeep.StartAsync(Ct);
        await Wait.UntilAsync(async () => await host.DueAtAsync(runId) is not null, describe: static () => "the node starts and finds the run");
        // The node of the other build took the message and stalled the run again.
        await StalledByAnotherBuildAsync();
        Clock.Advance(TimeSpan.FromMinutes(1));
        await Wait.UntilAsync(async () => await host.DueAtAsync(runId) is not null, describe: static () => "a minute later");

        (await host.DueAtAsync(runId)).Should().BeOnOrBefore(Clock.GetUtcNow());
        await upkeep.StopAsync(Ct);
        return;

        async Task StalledByAnotherBuildAsync() {
            await host.ExecuteAsync(
                $"UPDATE elarion_workflow_runs SET stalled_on_utc = {Clock.GetUtcNow()}, stall_reason = {"Another build."}, stall_build = {"another"} WHERE id = {runId}");
            await host.ExecuteAsync($"DELETE FROM elarion_queue_messages WHERE key = {runId.ToString("D")}");
        }
    }

    private Task<JobTestHost> DrainedHostAsync() {
        return HostAsync(configure: services => {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(Clock);
            WorkflowTestRegistration.Add(services, Steps);
        });
    }

    private static async Task<Guid> StartAsync(JobTestHost host, string tag) {
        await using var scope = host.CreateScope();
        return (await scope.Get<IWorkflows>().StartAsync<ScriptedWorkflow, ScriptInput>(new ScriptInput(tag), tag, Ct)).RunId;
    }

    private static async Task<WorkflowRunInfo?> GetAsync(JobTestHost host, Guid runId) {
        await using var scope = host.CreateScope();
        return await scope.Get<IWorkflows>().GetAsync(runId, Ct);
    }

    private static Task UpkeepAsync(JobTestHost host) => host.Services.GetRequiredService<WorkflowUpkeep>().RunAsync(Ct);

    private static Task<long> MessagesAsync(JobTestHost host) => host.ValueAsync<long>($"SELECT count(*) FROM elarion_queue_messages");
}

/// <summary>The options of the runs' retention (spec 0083, FR-050).</summary>
public sealed class WorkflowsOptionsTests {
    [Fact]
    public void Spec0083_FR050_TheConfiguration_WinsOverTheCode_AndADefaultStays() {
        var options = Options(static o => o.SucceededRetention = o.FailedRetention = TimeSpan.FromDays(1),
            ("Elarion:Workflows:FailedRetention", "30.00:00:00"));

        options.SucceededRetention.Should().Be(TimeSpan.FromDays(1));
        options.FailedRetention.Should().Be(TimeSpan.FromDays(30));
        Options(null).SucceededRetention.Should().Be(TimeSpan.FromDays(7));
        Options(null).FailedRetention.Should().Be(TimeSpan.FromDays(90));
    }

    [Theory]
    [InlineData("soon")]
    [InlineData("00:00:00")]
    public void Spec0083_FR050_ARetentionThatIsNoPositiveTimeSpan_IsRefusedByName(string value) {
        var read = () => Options(null, ("Elarion:Workflows:SucceededRetention", value));

        read.Should().Throw<InvalidOperationException>().WithMessage("*Elarion:Workflows:SucceededRetention*");
    }

    private static WorkflowsOptions Options(Action<WorkflowsOptions>? configure, params (string Key, string Value)[] settings) {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings.ToDictionary(static s => s.Key, static string? (s) => s.Value)).Build();
        var services = new ServiceCollection();
        services.AddElarionWorkflows(configuration, configure);
        using var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IOptions<WorkflowsOptions>>().Value;
    }
}
