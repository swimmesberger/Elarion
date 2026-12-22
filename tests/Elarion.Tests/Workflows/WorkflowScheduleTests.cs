using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Workflows;
using Elarion.Jobs;
using Elarion.Jobs.Operations;
using Elarion.Sql;
using Elarion.Sql.Sqlite;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Jobs;
using Elarion.Tests.Migrations;
using Elarion.Tests.SqlTenancy;
using Elarion.Workflows;
using Elarion.Workflows.Operations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.Workflows;

/// <summary>A workflow on a schedule (spec 0083, FR-047) on PostgreSQL. Skips when Docker is unavailable.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlWorkflowScheduleTests(PostgreSqlJobStoreFixture fixture)
    : WorkflowScheduleTests(fixture), IClassFixture<PostgreSqlJobStoreFixture>;

/// <summary>A workflow on a schedule (spec 0083, FR-047) on SQLite.</summary>
public sealed class SqliteWorkflowScheduleTests(SqliteJobStoreFixture fixture)
    : WorkflowScheduleTests(fixture), IClassFixture<SqliteJobStoreFixture>;

/// <summary>The workflow of the schedule tests, with a signal of its own that keeps a run open.</summary>
public sealed class ScheduledFlow : IWorkflow<ScriptInput> {
    public static readonly Signal<Approval> Go = new("go");

    public ValueTask<Result> RunAsync(ScriptInput input, IWorkflowRun run) => WorkflowScripts.RunAsync(input, run);
}

/// <summary>
/// A workflow on a schedule (spec 0083, FR-047): its schedule enqueues the job <c>{workflow}.schedule</c> by every rule of
/// a schedule on a job, and that job starts a run with the schedule's name as the run's key, so a fire while the last run is
/// open answers that run. The schedule is listed and operated by the Jobs module's schedule operations as any schedule. On
/// a fresh database per test, with a fake clock; the schedule's step and the runs run on the test support.
/// </summary>
public abstract class WorkflowScheduleTests(IJobStoreFixture fixture) : JobStoreTestBase(fixture) {
    private const string Name = "test.nightly";
    private const string ScheduleName = "test.nightly.schedule";

    private static readonly DateTimeOffset Start = new(2026, 12, 18, 6, 0, 0, TimeSpan.Zero);

    private readonly RecordingAuditTrail _trail = new();

    private StepScript Steps { get; } = new();

    private FakeTimeProvider Clock { get; } = new(Start);

    [Fact]
    public async Task Spec0083_FR047_AFireStartsARun_KeyedByTheSchedulesName_AndAFireWhileItIsOpen_AnswersTheOpenRun() {
        var tag = Tag();
        WorkflowScripts.On(tag, static async (input, run) => {
            var go = await run.WaitAsync(ScheduledFlow.Go, TimeSpan.FromDays(7));
            if (go is not { Granted: true }) return AppError.BusinessRule("Not now.");

            var done = await run.StepAsync("report", new ReadStep(input.Tag));
            return done.IsSuccess ? Result.Success() : done.Error;
        });
        var host = await ScheduledHostAsync(tag);

        (await StartDueAsync(host)).Should().ContainSingle("an interval starts at once");
        await DrainAsync(host);

        var first = await FindAsync(host);
        first.Should().NotBeNull("the schedule's job started a run");
        first!.Key.Should().Be(ScheduleName, "a scheduled run's key is its schedule's name");
        first.Workflow.Should().Be(Name);
        first.State.Should().Be(WorkflowRunState.Running);
        (await RunsAsync(host)).Should().Be(1);
        (await ScheduleJobsAsync(host, JobStates.Succeeded)).Should().Be(1, "the schedule's job ended with the start");

        Clock.Advance(TimeSpan.FromHours(1));
        (await StartDueAsync(host)).Should().ContainSingle("the schedule fires by its rules, though the run is open");
        await DrainAsync(host);

        (await RunsAsync(host)).Should().Be(1, "a fire while the last run is open answers that run");
        (await FindAsync(host))!.Id.Should().Be(first.Id);
        (await ScheduleJobsAsync(host, JobStates.Succeeded)).Should().Be(2, "the fire that found the open run succeeded");

        (await SignalAsync(host, new Approval(true))).Should().Be(WorkflowSignalOutcome.Accepted);
        await DrainAsync(host);
        (await GetAsync(host, first.Id))!.State.Should().Be(WorkflowRunState.Succeeded);

        Clock.Advance(TimeSpan.FromHours(1));
        await StartDueAsync(host);
        await DrainAsync(host);

        (await RunsAsync(host)).Should().Be(2, "once the last run ended, the next fire starts a run");
        var second = await FindAsync(host);
        second!.Id.Should().NotBe(first.Id);
        second.Key.Should().Be(ScheduleName);
        second.State.Should().Be(WorkflowRunState.Running);
        Steps.CallsOf(tag).Should().ContainSingle("only the first run reached its step");
    }

    [Fact]
    public async Task Spec0083_FR047_TheSchedule_IsListedPausedResumedAndRunNow_ByTheJobsModulesScheduleOperations() {
        var tag = Tag();
        WorkflowScripts.On(tag, static async (input, run) => {
            var done = await run.StepAsync("report", new ReadStep(input.Tag));
            return done.IsSuccess ? Result.Success() : done.Error;
        });
        var host = await ScheduledHostAsync(tag, operations: true);

        var listed = await OkAsync(await CallAsync<ListSchedules, ScheduleList>(host, new ListSchedules()));
        var schedule = listed.Schedules.Should().ContainSingle(static s => s.Name == ScheduleName).Which;
        schedule.Every.Should().Be("1h");
        schedule.IsEnabled.Should().BeTrue();

        await StartDueAsync(host);
        await DrainAsync(host);
        (await RunsAsync(host)).Should().Be(1);

        var paused = await OkAsync(await CallAsync<PauseSchedule, ScheduleInfo>(host,
            new PauseSchedule { Name = ScheduleName, Note = "month end" }));
        paused.PausedAt.Should().NotBeNull();
        Clock.Advance(TimeSpan.FromHours(2));
        (await StartDueAsync(host)).Should().BeEmpty("a paused schedule starts nothing");
        await DrainAsync(host);
        (await RunsAsync(host)).Should().Be(1);

        await OkAsync(await CallAsync<ResumeSchedule, ScheduleInfo>(host, new ResumeSchedule { Name = ScheduleName }));
        (await StartDueAsync(host)).Should().BeEmpty("a resume runs the next time, not one that passed while paused");
        Clock.Advance(TimeSpan.FromHours(1));
        (await StartDueAsync(host)).Should().ContainSingle();
        await DrainAsync(host);
        (await RunsAsync(host)).Should().Be(2);

        var now = await OkAsync(await CallAsync<RunScheduleNow, EnqueuedJob>(host, new RunScheduleNow { Name = ScheduleName }));
        now.Outcome.Should().Be(EnqueueOutcome.Created);
        await DrainAsync(host);
        (await RunsAsync(host)).Should().Be(3, "a run now starts a run at once");
        (await host.GetAsync(now.Id)).State.Should().Be(JobState.Succeeded);
        _trail.Records.Select(static r => r.Action).Should()
            .Contain([JobsModule.PauseSchedule, JobsModule.ResumeSchedule, JobsModule.RunScheduleNow]);
    }

    [Fact]
    public async Task Spec0083_FR047_ARunNowWhileTheRunIsOpen_StartsNothing() {
        var tag = Tag();
        WorkflowScripts.On(tag, static async (_, run) => {
            await run.WaitAsync(ScheduledFlow.Go, TimeSpan.FromDays(7));
            return Result.Success();
        });
        var host = await ScheduledHostAsync(tag);
        await StartDueAsync(host);
        await DrainAsync(host);
        var open = await FindAsync(host);

        await using (var scope = host.CreateScope())
            (await scope.Get<ISchedules>().RunNowAsync(ScheduleName, Ct)).Should().NotBeNull();
        await DrainAsync(host);

        (await RunsAsync(host)).Should().Be(1);
        (await FindAsync(host))!.Id.Should().Be(open!.Id);
    }

    private Task<JobTestHost> ScheduledHostAsync(string tag, bool operations = false) {
        return HostAsync(configure: services => {
            services.AddSingleton<TimeProvider>(Clock);
            WorkflowTestRegistration.Add(services, Steps);
            services.AddSingleton(WorkflowTestRegistration.Describe<ScheduledFlow>(Name, []) with {
                Signals = [ScheduledFlow.Go],
                Schedule = new JobSchedule { Every = "1h", CreateCommand = () => new ScriptInput(tag) },
                ScheduleCommandType = typeof(WorkflowScheduleCommand<ScheduledFlow>)
            });
            if (operations) {
                JobOperationsTests.ComposeModule(services, _trail);
                JobsModulePartElarionModuleServices.ConfigureDefaultServices(services);
            }
        });
    }

    private static Task<IReadOnlyList<Guid>> StartDueAsync(JobTestHost host) {
        return host.Services.GetRequiredService<IJobTestSupport>()
            .StartDueSchedulesAsync(host.Services.GetRequiredService<IServiceScopeFactory>(), Ct);
    }

    private static Task<IReadOnlyList<JobAttemptReport>> DrainAsync(JobTestHost host) {
        return host.Services.GetRequiredService<IJobTestSupport>()
            .RunDueAsync(host.Services.GetRequiredService<IServiceScopeFactory>(), 100, Ct);
    }

    private static async Task<WorkflowRunInfo?> FindAsync(JobTestHost host) {
        await using var scope = host.CreateScope();
        return await scope.Get<IWorkflows>().FindAsync<ScheduledFlow>(ScheduleName, Ct);
    }

    private static async Task<WorkflowRunInfo?> GetAsync(JobTestHost host, Guid runId) {
        await using var scope = host.CreateScope();
        return await scope.Get<IWorkflows>().GetAsync(runId, Ct);
    }

    private static async Task<WorkflowSignalOutcome> SignalAsync(JobTestHost host, Approval value) {
        await using var scope = host.CreateScope();
        return await scope.Get<IWorkflows>().SignalAsync(ScheduledFlow.Go, ScheduleName, value, Ct);
    }

    private static Task<long> RunsAsync(JobTestHost host) {
        return host.ValueAsync<long>($"SELECT count(*) FROM elarion_workflow_runs WHERE workflow = {Name}");
    }

    private static Task<long> ScheduleJobsAsync(JobTestHost host, string state) {
        return host.ValueAsync<long>(
            $"SELECT count(*) FROM elarion_jobs WHERE name = {ScheduleName} AND schedule_name = {ScheduleName} AND state = {state}");
    }

    private static async Task<Result<TResponse>> CallAsync<TRequest, TResponse>(JobTestHost host, TRequest request) {
        await using var scope = host.CreateScope();
        scope.Get<JobOperationsTests.TestCaller>().Role = JobOperationsTests.Operator;
        return await scope.Get<Elarion.Abstractions.IHandler<TRequest, Result<TResponse>>>().HandleAsync(request, Ct);
    }

    private static Task<T> OkAsync<T>(Result<T> result) {
        result.IsSuccess.Should().BeTrue(result.IsSuccess ? null : $"{result.Error.Code}: {result.Error.Message}");
        return Task.FromResult(result.Value);
    }
}

/// <summary>
/// A workflow on a schedule under a store per tenant (spec 0083, FR-047), as a schedule on a job (spec 0069, FR-022): the
/// worker goes through every tenant's store, so the schedule fires once in each and starts one run per tenant, keyed by the
/// schedule's name; the Jobs module lists each tenant's schedule in that tenant. SQLite only, as the store per tenant's
/// other tests.
/// </summary>
public sealed class WorkflowTenantScheduleTests(SqliteMigrationsFixture fixture) : IClassFixture<SqliteMigrationsFixture> {
    private const string Name = "test.tenant-nightly";
    private const string ScheduleName = "test.tenant-nightly.schedule";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _catalog = fixture.CreateConnectionString();
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "elarion_workflow_schedules_" + Guid.CreateVersion7().ToString("N"));

    [Fact]
    public async Task Spec0083_FR047_UnderAStorePerTenant_TheScheduleFiresOnceInEachTenantsStore_AndStartsOneRunPerTenant() {
        var tag = "t" + Guid.NewGuid().ToString("N");
        WorkflowScripts.On(tag, static async (_, run) => {
            await run.WaitAsync(ScheduledFlow.Go, TimeSpan.FromDays(7));
            return Result.Success();
        });
        await using var host = TenantHost.Create(services => {
            services.AddElarionSqliteTenantStores(_catalog, _directory);
            services.AddLogging();
            JobStoreRegistration.Add(services, StoreHost.Sql, new JobScript());
            WorkflowTestRegistration.Add(services, new StepScript(), drain: false);
            services.AddSingleton(WorkflowTestRegistration.Describe<ScheduledFlow>(Name, []) with {
                Signals = [ScheduledFlow.Go],
                Schedule = new JobSchedule { Every = "1h", CreateCommand = () => new ScriptInput(tag) },
                ScheduleCommandType = typeof(WorkflowScheduleCommand<ScheduledFlow>)
            });
            JobOperationsTests.ComposeModule(services, new RecordingAuditTrail());
        });
        await host.MigrateAsync(Ct);
        await host.Stores.ProvisionAsync("acme", cancellationToken: Ct);
        await host.Stores.ProvisionAsync("globex", cancellationToken: Ct);

        var worker = host.Services.GetRequiredService<JobWorker>();
        await worker.StartAsync(Ct);
        try {
            await Wait.UntilAsync(async () => await RunsAsync(host, "acme") == 1 && await RunsAsync(host, "globex") == 1);
            // A few more polls of every store: an interval of an hour fires once now, and not again.
            var polls = worker.Polls;
            await Wait.UntilAsync(() => worker.Polls > polls + 10);
        }
        finally {
            await worker.StopAsync(CancellationToken.None);
        }

        foreach (var tenant in new[] { "acme", "globex" }) {
            (await RunsAsync(host, tenant)).Should().Be(1, $"the schedule started one run in {tenant}'s store");
            (await ScheduleJobsAsync(host, tenant)).Should().ContainSingle($"the schedule fired once in {tenant}'s store");
            await using var scope = host.Enter(tenant);
            var run = await scope.ServiceProvider.GetRequiredService<IWorkflows>().FindAsync<ScheduledFlow>(ScheduleName, Ct);
            run.Should().NotBeNull();
            run!.Key.Should().Be(ScheduleName, "a scheduled run's key is its schedule's name, in every tenant");
            run.State.Should().Be(WorkflowRunState.Running);
        }

        var acme = await ListedAsync(host, "acme");
        var globex = await ListedAsync(host, "globex");
        acme.LastJobId.Should().Be((await ScheduleJobsAsync(host, "acme")).Single(), "a tenant lists its own store's schedule");
        globex.LastJobId.Should().Be((await ScheduleJobsAsync(host, "globex")).Single());
        acme.LastJobId.Should().NotBe(globex.LastJobId!.Value);
    }

    private static async Task<long> RunsAsync(TenantHost host, string tenant) {
        await using var scope = host.Enter(tenant);
        return await scope.ServiceProvider.GetRequiredService<ISqlSession>()
            .QueryValueAsync<long>($"SELECT count(*) FROM elarion_workflow_runs WHERE workflow = {Name}", Ct);
    }

    private static async Task<List<Guid>> ScheduleJobsAsync(TenantHost host, string tenant) {
        await using var scope = host.Enter(tenant);
        return await scope.ServiceProvider.GetRequiredService<ISqlSession>()
            .QueryValuesAsync<Guid>($"SELECT id FROM elarion_jobs WHERE schedule_name = {ScheduleName}", Ct);
    }

    private static async Task<ScheduleInfo> ListedAsync(TenantHost host, string tenant) {
        await using var scope = host.Enter(tenant);
        scope.ServiceProvider.GetRequiredService<JobOperationsTests.TestCaller>().Role = JobOperationsTests.Operator;
        var listed = await scope.ServiceProvider.GetRequiredService<IHandler<ListSchedules, Result<ScheduleList>>>()
            .HandleAsync(new ListSchedules(), Ct);
        listed.IsSuccess.Should().BeTrue(listed.IsSuccess ? null : listed.Error.Message);
        return listed.Value.Schedules.Should().ContainSingle(static s => s.Name == ScheduleName).Which;
    }
}
