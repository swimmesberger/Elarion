using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Workflows;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Elarion.Sql.Sqlite;
using Elarion.Sql.Tenancy;
using Elarion.Testing.PostgreSql;
using Elarion.Testing.Sql;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Jobs;
using Elarion.Tests.SqlTenancy;
using Elarion.Workflows.Operations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.Workflows;

/// <summary>The test host's workflows on SQLite.</summary>
public sealed class SqliteWorkflowTestHostTests : WorkflowTestHostScenarios {
    protected override TestDatabaseServer Server => SqliteTestServer.Default;

    protected override void AddDatabase(IServiceCollection services, ElarionTestDatabase database) {
        services.AddElarionSqlite(database.ConnectionString);
    }

    protected override void AddTenantStores(IServiceCollection services, ElarionTestDatabase database) {
        services.AddElarionTenantStores(SqliteTenantStores.In(database.ConnectionString, database.TenantDirectory!));
    }
}

/// <summary>The test host's workflows on PostgreSQL.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlWorkflowTestHostTests : WorkflowTestHostScenarios {
    protected override TestDatabaseServer Server => PostgreSqlTestServer.Default;

    protected override void AddDatabase(IServiceCollection services, ElarionTestDatabase database) {
        services.AddElarionPostgreSql(database.ConnectionString);
    }

    protected override void AddTenantStores(IServiceCollection services, ElarionTestDatabase database) {
        services.AddElarionTenantStores(PostgreSqlTenantStores.On(database.ConnectionString));
    }
}

/// <summary>
/// The test host's workflows (spec 0083, FR-040, FR-041): <c>host.Workflows.RunDueAsync()</c> advances a run and runs
/// its steps' jobs, and fails the test when the run's method asks for other steps on its replay than its record holds. Under a store
/// per tenant a run lives in its tenant's store, and a call in no tenant is refused by name (FR-007).
/// </summary>
public abstract class WorkflowTestHostScenarios {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly StepScript _steps = new();

    protected abstract TestDatabaseServer Server { get; }

    protected abstract void AddDatabase(IServiceCollection services, ElarionTestDatabase database);

    protected abstract void AddTenantStores(IServiceCollection services, ElarionTestDatabase database);

    [Fact]
    public async Task Spec0083_FR040_TheTestHost_AdvancesARun_OnTheTest() {
        await using var host = await StartAsync(new WorkflowsHost(this));
        await host.ResetAsync(Ct);
        var tag = Tag();
        WorkflowScripts.On(tag, static async (input, run) => {
            var first = await run.StepAsync("first", new ReadStep(input.Tag, 1));
            var second = await run.StepAsync("second", new ReadStep(input.Tag, first.Value.Number + 1));
            return second.IsSuccess ? Result.Success() : second.Error;
        });
        var start = await StartAsync(host, tag);

        await host.Workflows.RunDueAsync(Ct);

        var run = await host.RunInScopeAsync((services, ct) => services.GetRequiredService<IWorkflows>()
            .GetAsync(start.RunId, ct).AsTask(), cancellationToken: Ct);
        run!.State.Should().Be(WorkflowRunState.Succeeded);
        _steps.CallsOf(tag).Select(static c => c.Number).Should().Equal(1, 2);
    }

    [Fact]
    public async Task Spec0083_FR040_TheTestHost_AnswersARunWithItsSteps() {
        await using var host = await StartAsync(new WorkflowsHost(this));
        await host.ResetAsync(Ct);
        var tag = Tag();
        WorkflowScripts.On(tag, static async (input, run) => {
            var first = await run.StepAsync("first", new ReadStep(input.Tag, 1));
            await run.WaitAsync(ScriptedWorkflow.Approval, TimeSpan.FromDays(1));
            return first.IsSuccess ? Result.Success() : first.Error;
        });
        var start = await StartAsync(host, tag);

        await host.Workflows.RunDueAsync(Ct);

        var run = await host.Workflows.GetAsync(start.RunId, Ct);
        run!.State.Should().Be(WorkflowRunState.Running);
        run.Steps.Select(static s => (s.Name, s.State)).Should().Equal(
            ("first", WorkflowStepState.Succeeded), ("@signal:approval#1", WorkflowStepState.Waiting));
        run.Steps[1].Until.Should().NotBeNull("the wait has a timeout");
        (await host.Workflows.FindAsync<ScriptedWorkflow>(tag, Ct))!.Id.Should().Be(start.RunId);
        (await host.Workflows.GetAsync(Guid.CreateVersion7(), Ct)).Should().BeNull();
    }

    [Fact]
    public async Task Spec0083_FR041_TheTestHost_FailsATestWhoseMethodAsksForOtherStepsOnReplay_NamingTheStep() {
        await using var host = await StartAsync(new WorkflowsHost(this));
        await host.ResetAsync(Ct);
        var tag = Tag();
        var calls = 0;
        WorkflowScripts.On(tag, async (input, run) => {
            // A step named from a clock or a counter: the replay asks for another one than the advance recorded.
            await run.StepAsync($"step-{Interlocked.Increment(ref calls)}", new ReadStep(input.Tag));
            return Result.Success();
        });
        await StartAsync(host, tag);

        var drain = () => host.Workflows.RunDueAsync(Ct);

        var thrown = await drain.Should().ThrowAsync<InvalidOperationException>();
        thrown.Which.Message.Should().Contain("does not replay").And.Contain("'step-2'").And.Contain("'step-1'");
    }

    [Fact]
    public async Task Spec0083_FR040_FR021_TheTestHost_MovesTheClock_AndADelayEnds_AndAWaitTimesOut() {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero));
        await using var host = await StartAsync(new WorkflowsHost(this, clock));
        await host.ResetAsync(Ct);
        var tag = Tag();
        WorkflowScripts.On(tag, static async (input, run) => {
            await run.DelayAsync(TimeSpan.FromDays(1));
            var approval = await run.WaitAsync(ScriptedWorkflow.Approval, TimeSpan.FromDays(3));
            var after = await run.StepAsync("after", new ReadStep(input.Tag, approval is null ? 0 : 1));
            return after.IsSuccess ? Result.Success() : after.Error;
        });
        var start = await StartAsync(host, tag);

        await host.Workflows.RunDueAsync(Ct);
        (await host.Workflows.GetAsync(start.RunId, Ct))!.Advances.Should().Be(1, "the run advanced to its delay");
        await host.Workflows.AdvanceAsync(TimeSpan.FromHours(23), Ct);
        (await host.Workflows.GetAsync(start.RunId, Ct))!.Advances.Should().Be(1, "the delay has not ended");
        await host.Workflows.AdvanceAsync(TimeSpan.FromHours(1), Ct);
        (await host.Workflows.GetAsync(start.RunId, Ct))!.Advances.Should().Be(2, "the delay ended, and the run waits");
        await host.Workflows.AdvanceAsync(TimeSpan.FromDays(3), Ct);

        var run = await host.RunInScopeAsync((services, ct) => services.GetRequiredService<IWorkflows>()
            .GetAsync(start.RunId, ct).AsTask(), cancellationToken: Ct);
        run!.State.Should().Be(WorkflowRunState.Succeeded);
        run.Advances.Should().Be(3, "the wait timed out");
        run.Steps.Select(static s => (s.Name, s.State)).Should().Equal(
            ("@delay#1", WorkflowStepState.Succeeded), ("@signal:approval#1", WorkflowStepState.TimedOut),
            ("after", WorkflowStepState.Succeeded));
        _steps.CallsOf(tag).Should().ContainSingle().Which.Number.Should().Be(0, "the wait answered nothing");
    }

    [Fact]
    public async Task Spec0083_FR041_TheTestHost_FailsATestWhoseMethodTakesAnotherPathBeforeAWait_OnReplay() {
        await using var host = await StartAsync(new WorkflowsHost(this));
        await host.ResetAsync(Ct);
        var tag = Tag();
        var calls = 0;
        WorkflowScripts.On(tag, async (input, run) => {
            if (Interlocked.Increment(ref calls) > 1) await run.StepAsync("sneaked", new ReadStep(input.Tag));
            await run.WaitAsync(ScriptedWorkflow.Approval, TimeSpan.FromDays(1));
            return Result.Success();
        });
        await StartAsync(host, tag);

        var drain = () => host.Workflows.RunDueAsync(Ct);

        var thrown = await drain.Should().ThrowAsync<InvalidOperationException>();
        thrown.Which.Message.Should().Contain("does not replay").And.Contain("'sneaked'").And.Contain("'@signal:approval#1'");
    }

    [Fact]
    public async Task Spec0083_FR012_TheTestHost_AdvancesTheRun_RunsItsStepsJob_AndAdvancesAgain_UntilNothingIsDue() {
        await using var host = await StartAsync(new WorkflowsHost(this));
        await host.ResetAsync(Ct);
        var tag = Tag();
        _steps.On(tag, static call => Task.FromResult(Result<StepValue>.Success(new StepValue(call.Tag, 3))));
        WorkflowScripts.On(tag, static async (input, run) => {
            var mailed = await run.StepAsync("mail", new OnceJobStep(input.Tag));
            if (!mailed.IsSuccess) return mailed.Error;
            var next = await run.StepAsync("after", new ReadStep(input.Tag + "-after", mailed.Value.Number + 1));
            return next.IsSuccess ? Result.Success() : next.Error;
        });
        var start = await StartAsync(host, tag);

        await host.Workflows.RunDueAsync(Ct);

        var run = await host.RunInScopeAsync((services, ct) => services.GetRequiredService<IWorkflows>()
            .GetAsync(start.RunId, ct).AsTask(), cancellationToken: Ct);
        run!.State.Should().Be(WorkflowRunState.Succeeded);
        _steps.CallsOf(tag + "-after").Should().ContainSingle().Which.Number.Should().Be(4);
    }

    [Fact]
    public async Task Spec0083_FR012_UnderAStorePerTenant_AStepsJob_RunsInTheStoreOfTheRunsTenant() {
        await using var host = await StartAsync(new TenantWorkflowsHost(this));
        var tag = Tag();
        WorkflowScripts.On(tag, static async (input, run) => {
            var mailed = await run.StepAsync("mail", new OnceJobStep(input.Tag));
            return mailed.IsSuccess ? Result.Success() : mailed.Error;
        });

        var start = await host.RunInScopeAsync("acme", (services, ct) => services.GetRequiredService<IWorkflows>()
            .StartAsync<ScriptedWorkflow, ScriptInput>(new ScriptInput(tag), "mail:7", ct).AsTask(), cancellationToken: Ct);
        await host.WorkflowsIn("acme").RunDueAsync(Ct);

        _steps.CallsOf(tag).Should().ContainSingle().Which.TenantId.Should().Be("acme", "the job runs in the run's tenant");
        (await GetInAsync(host, "acme", start.RunId))!.State.Should().Be(WorkflowRunState.Succeeded);
        (await JobRowsInAsync(host, "acme", start.RunId)).Should().Be(1, "the step's job is in acme's store");
        (await JobRowsInAsync(host, "globex", start.RunId)).Should().Be(0);
    }

    [Fact]
    public async Task Spec0083_FR007_UnderAStorePerTenant_ARunLivesInItsTenantsStore_AndIsInvisibleToAnother() {
        await using var host = await StartAsync(new TenantWorkflowsHost(this));
        var tag = Tag();
        WorkflowScripts.On(tag, static async (input, run) => {
            var step = await run.StepAsync("read", new ReadStep(input.Tag));
            return step.IsSuccess ? Result.Success() : step.Error;
        });

        var start = await host.RunInScopeAsync("acme", (services, ct) => services.GetRequiredService<IWorkflows>()
            .StartAsync<ScriptedWorkflow, ScriptInput>(new ScriptInput(tag), "stack:7", ct).AsTask(), cancellationToken: Ct);
        await host.WorkflowsIn("globex").RunDueAsync(Ct);
        _steps.CallsOf(tag).Should().BeEmpty("the run's message is in acme's store");
        await host.WorkflowsIn("acme").RunDueAsync(Ct);

        start.Outcome.Should().Be(WorkflowStartOutcome.Started);
        _steps.CallsOf(tag).Should().ContainSingle().Which.TenantId.Should().Be("acme", "the steps run in the run's tenant");
        (await GetInAsync(host, "acme", start.RunId))!.State.Should().Be(WorkflowRunState.Succeeded);
        (await GetInAsync(host, "globex", start.RunId)).Should().BeNull();
        (await host.WorkflowsIn("acme").GetAsync(start.RunId, Ct))!.Steps.Should().ContainSingle()
            .Which.Name.Should().Be("read", "the test host reads the run in its tenant");
        (await host.WorkflowsIn("globex").GetAsync(start.RunId, Ct)).Should().BeNull();
        (await host.RunInScopeAsync("globex", (services, ct) => services.GetRequiredService<IWorkflows>()
            .FindAsync<ScriptedWorkflow>("stack:7", ct).AsTask(), cancellationToken: Ct)).Should().BeNull();
        (await RunRowsInAsync(host, "acme")).Should().Be(1);
        (await RunRowsInAsync(host, "globex")).Should().Be(0, "globex's store keeps none of acme's runs");

        var globex = await host.RunInScopeAsync("globex", (services, ct) => services.GetRequiredService<IWorkflows>()
            .StartAsync<ScriptedWorkflow, ScriptInput>(new ScriptInput(tag), "stack:7", ct).AsTask(), cancellationToken: Ct);
        globex.Outcome.Should().Be(WorkflowStartOutcome.Started, "the key is the tenant's");
    }

    [Fact]
    public async Task Spec0083_FR007_UnderAStorePerTenant_ACallInNoTenantOrInTheSystemScope_IsRefusedByName() {
        await using var host = await StartAsync(new TenantWorkflowsHost(this));
        var tag = Tag();

        var start = () => host.RunInScopeAsync((services, ct) => services.GetRequiredService<IWorkflows>()
            .StartAsync<ScriptedWorkflow, ScriptInput>(new ScriptInput(tag), "stack:7", ct).AsTask(), cancellationToken: Ct);
        var get = () => host.RunInScopeAsync((services, ct) => services.GetRequiredService<IWorkflows>()
            .GetAsync(Guid.CreateVersion7(), ct).AsTask(), cancellationToken: Ct);
        var find = () => host.RunInScopeAsync((services, ct) => services.GetRequiredService<IWorkflows>()
            .FindAsync<ScriptedWorkflow>("stack:7", ct).AsTask(), cancellationToken: Ct);
        var inSystemScope = () => host.RunInScopeAsync("acme", async (services, ct) => {
            using var system = services.GetRequiredService<ITenantContext>().SystemScope();
            return await services.GetRequiredService<IWorkflows>()
                .StartAsync<ScriptedWorkflow, ScriptInput>(new ScriptInput(tag), "stack:7", ct);
        }, cancellationToken: Ct);

        (await start.Should().ThrowAsync<InvalidOperationException>()).Which.Message
            .Should().Contain("The workflow 'test.scripted' cannot be started in no tenant or in the system scope")
            .And.Contain("workflows run only inside a tenant").And.Contain("ITenantContext.Scope");
        (await get.Should().ThrowAsync<InvalidOperationException>()).Which.Message
            .Should().Contain("cannot be read in no tenant").And.Contain("workflows run only inside a tenant");
        (await find.Should().ThrowAsync<InvalidOperationException>()).Which.Message
            .Should().Contain("cannot be found in no tenant").And.Contain("workflows run only inside a tenant");
        (await inSystemScope.Should().ThrowAsync<InvalidOperationException>()).Which.Message
            .Should().Contain("workflows run only inside a tenant");
        (await RunRowsInAsync(host, "acme")).Should().Be(0);
    }

    [Fact]
    public async Task Spec0083_FR042_UnderAStorePerTenant_AnOperationOnRunsInNoTenant_IsRefused_AndInTheTenantAnswers() {
        await using var host = await StartAsync(new TenantWorkflowsHost(this, static services =>
            WorkflowOperationsTests.ComposeModules(services, new RecordingAuditTrail())));
        var tag = Tag();
        WorkflowScripts.On(tag, static async (input, run) => {
            var step = await run.StepAsync("read", new ReadStep(input.Tag));
            return step.IsSuccess ? Result.Success() : step.Error;
        });
        var start = await host.RunInScopeAsync("acme", (services, ct) => services.GetRequiredService<IWorkflows>()
            .StartAsync<ScriptedWorkflow, ScriptInput>(new ScriptInput(tag), "stack:7", ct).AsTask(), cancellationToken: Ct);
        await host.WorkflowsIn("acme").RunDueAsync(Ct);

        var inNoTenant = await host.RunInScopeAsync((services, ct) => ListAsync(services, ct), cancellationToken: Ct);
        var getInNoTenant = await host.RunInScopeAsync((services, ct) => services
            .GetRequiredService<IHandler<GetRun, Result<WorkflowRunDetails>>>()
            .HandleAsync(new GetRun { Id = start.RunId }, ct).AsTask(), cancellationToken: Ct);
        var withPermission = await host.RunInScopeAsync((services, ct) => {
            services.GetRequiredService<JobOperationsTests.TestCaller>().Role = JobOperationsTests.Application;
            return ListAsync(services, ct);
        }, cancellationToken: Ct);
        var inSystemScope = await host.RunInScopeAsync("acme", async (services, ct) => {
            using var system = services.GetRequiredService<ITenantContext>().SystemScope();
            return await ListAsync(services, ct);
        }, cancellationToken: Ct);
        var inAcme = await host.RunInScopeAsync("acme", (services, ct) => ListAsync(services, ct), cancellationToken: Ct);

        inNoTenant.Error.Code.Should().Be(WorkflowOperationErrors.TenantRequired);
        inNoTenant.Error.Kind.Should().Be(ErrorKind.Forbidden);
        inNoTenant.Error.Message.Should().Contain("Repeat it in the tenant of the run");
        getInNoTenant.Error.Code.Should().Be(WorkflowOperationErrors.TenantRequired);
        withPermission.Error.Code.Should().Be(WorkflowOperationErrors.TenantRequired, "there are no runs outside a tenant to reach");
        inSystemScope.Error.Code.Should().Be(WorkflowOperationErrors.TenantRequired);
        inAcme.IsSuccess.Should().BeTrue(inAcme.IsSuccess ? null : inAcme.Error.Message);
        inAcme.Value.Items.Should().ContainSingle().Which.Id.Should().Be(start.RunId);

        // Spec 0165, FR-023 and FR-024.
        var many = await host.RunInScopeAsync((services, ct) => services
            .GetRequiredService<IHandler<CancelRuns, Result<CancelledRuns>>>()
            .HandleAsync(new CancelRuns { Filter = new WorkflowRunFilter { Key = "stack:7" }, Undo = false }, ct).AsTask(), cancellationToken: Ct);
        var retried = await host.RunInScopeAsync((services, ct) => services
            .GetRequiredService<IHandler<RetryRun, Result<RepairedRun>>>()
            .HandleAsync(new RetryRun { Id = start.RunId }, ct).AsTask(), cancellationToken: Ct);
        var previewed = await host.RunInScopeAsync((services, ct) => services
            .GetRequiredService<IHandler<RetryRun, Result<RepairedRun>>>()
            .HandleAsync(new RetryRun { Id = start.RunId, Preview = true }, ct).AsTask(), cancellationToken: Ct);
        var workflows = await host.RunInScopeAsync((services, ct) => WorkflowsAsync(services, ct), cancellationToken: Ct);
        var inTenant = await host.RunInScopeAsync("acme", (services, ct) => WorkflowsAsync(services, ct), cancellationToken: Ct);
        many.Error.Code.Should().Be(WorkflowOperationErrors.TenantRequired);
        retried.Error.Code.Should().Be(WorkflowOperationErrors.TenantRequired);
        previewed.Error.Code.Should().Be(ErrorCodes.PreviewUnsupported, "there is no database to roll a preview back in");
        workflows.Value.Workflows.Select(static w => w.Name).Should().Contain(WorkflowTestRegistration.Scripted);
        workflows.Value.Workflows.Should().OnlyContain(static w => w.Runs == null && w.IsKnown);
        inTenant.Value.Workflows.Single(static w => w.Name == WorkflowTestRegistration.Scripted).Runs!.Open.Should().Be(0);

        static Task<Result<WorkflowList>> WorkflowsAsync(IServiceProvider services, CancellationToken ct) {
            return services.GetRequiredService<IHandler<ListWorkflows, Result<WorkflowList>>>()
                .HandleAsync(new ListWorkflows(), ct).AsTask();
        }

        static Task<Result<WorkflowRunPage>> ListAsync(IServiceProvider services, CancellationToken ct) {
            return services.GetRequiredService<IHandler<ListRuns, Result<WorkflowRunPage>>>()
                .HandleAsync(new ListRuns(), ct).AsTask();
        }
    }

    [Fact]
    public async Task Spec0083_FR034_UnderAStorePerTenant_TheCheckCoversEveryTenantsStore_AndTenantLimitsItToOne() {
        await using var host = await StartAsync(new TenantWorkflowsHost(this));
        var stalls = Tag();
        var fits = Tag();
        WorkflowScripts.On(stalls, static async (input, run) => {
            await run.StepAsync("backup", new ReadStep(input.Tag, 1));
            await run.StepAsync("deploy", new ReadStep(input.Tag, 2));
            await run.WaitAsync(ScriptedWorkflow.Approval, TimeSpan.FromDays(3));
            return Result.Success();
        });
        WorkflowScripts.On(fits, static async (_, run) => {
            await run.WaitAsync(ScriptedWorkflow.Approval, TimeSpan.FromDays(3));
            return Result.Success();
        });
        var acmeRun = await host.RunInScopeAsync("acme", (services, ct) => services.GetRequiredService<IWorkflows>()
            .StartAsync<ScriptedWorkflow, ScriptInput>(new ScriptInput(stalls), "a", ct).AsTask(), cancellationToken: Ct);
        await host.RunInScopeAsync("globex", (services, ct) => services.GetRequiredService<IWorkflows>()
            .StartAsync<ScriptedWorkflow, ScriptInput>(new ScriptInput(fits), "b", ct).AsTask(), cancellationToken: Ct);
        await host.WorkflowsIn("acme").RunDueAsync(Ct);
        await host.WorkflowsIn("globex").RunDueAsync(Ct);
        // The new build puts a step between the two acme's run has done.
        WorkflowScripts.On(stalls, static async (input, run) => {
            await run.StepAsync("backup", new ReadStep(input.Tag, 1));
            await run.StepAsync("check", new ReadStep(input.Tag, 3));
            await run.StepAsync("deploy", new ReadStep(input.Tag, 2));
            await run.WaitAsync(ScriptedWorkflow.Approval, TimeSpan.FromDays(3));
            return Result.Success();
        });

        var all = await WorkflowStallTests.CheckAsync(host.Registrations, "check");
        var globex = await WorkflowStallTests.CheckAsync(host.Registrations, "check", "--tenant", "globex");
        var acme = await WorkflowStallTests.CheckAsync(host.Registrations, "check", "--tenant", "acme", "--json");

        all.ExitCode.Should().Be(1, all.Output);
        var acmeSection = all.Output[all.Output.IndexOf("Tenant 'acme':", StringComparison.Ordinal)
                                     ..all.Output.IndexOf("Tenant 'globex':", StringComparison.Ordinal)];
        acmeSection.Should().MatchRegex($@"(?m)^test\.scripted\s+a\s+{acmeRun.RunId}\s+steps differ\s+2\s+deploy\s+check");
        all.Output[all.Output.IndexOf("Tenant 'globex':", StringComparison.Ordinal)..]
            .Should().Contain("Every open run fits this build (1 run replayed).");
        globex.ExitCode.Should().Be(0, globex.Output);
        globex.Output.Should().Contain("Tenant 'globex':").And.NotContain("Tenant 'acme'").And.NotContain(acmeRun.RunId.ToString());
        acme.ExitCode.Should().Be(1, acme.Output);
        using var document = System.Text.Json.JsonDocument.Parse(acme.Output);
        var store = document.RootElement.GetProperty("stores").EnumerateArray().Should().ContainSingle().Subject;
        store.GetProperty("kind").GetString().Should().Be("Tenant");
        store.GetProperty("tenantId").GetString().Should().Be("acme");
        store.GetProperty("runs")[0].GetProperty("runId").GetGuid().Should().Be(acmeRun.RunId);
        _steps.CallsOf(stalls).Select(static c => c.Number).Should().Equal([1, 2], "the check sent no step");
    }

    private static Task<WorkflowRunInfo?> GetInAsync(TenantStoreTestFixture host, string tenant, Guid runId) {
        return host.RunInScopeAsync(tenant, (services, ct) => services.GetRequiredService<IWorkflows>()
            .GetAsync(runId, ct).AsTask(), cancellationToken: Ct);
    }

    private static Task<long> RunRowsInAsync(TenantStoreTestFixture host, string tenant) {
        return host.RunInScopeAsync(tenant, (services, ct) => services.GetRequiredService<ISqlSession>()
            .QueryValueAsync<long>($"SELECT count(*) FROM elarion_workflow_runs", ct), cancellationToken: Ct);
    }

    private static Task<long> JobRowsInAsync(TenantStoreTestFixture host, string tenant, Guid runId) {
        return host.RunInScopeAsync(tenant, (services, ct) => services.GetRequiredService<ISqlSession>()
            .QueryValueAsync<long>($"SELECT count(*) FROM elarion_jobs WHERE parent_id = {runId}", ct), cancellationToken: Ct);
    }

    private static Task<WorkflowStart> StartAsync(ElarionTestFixture host, string tag) {
        return host.RunInScopeAsync((services, ct) => services.GetRequiredService<IWorkflows>()
            .StartAsync<ScriptedWorkflow, ScriptInput>(new ScriptInput(tag), tag, ct).AsTask(), cancellationToken: Ct);
    }

    private static async Task<T> StartAsync<T>(T host) where T : ElarionTestFixture {
        await host.InitializeAsync();
        Assert.SkipWhen(host.UnavailableReason is not null, host.UnavailableReason ?? "");
        return host;
    }

    private static string Tag() {
        return "t" + Guid.NewGuid().ToString("N");
    }

    /// <summary>A host with the workflow store, its job worker off as a test host's is, on <paramref name="clock"/> if given.</summary>
    private sealed class WorkflowsHost(WorkflowTestHostScenarios scenarios, TimeProvider? clock = null)
        : ElarionTestFixture(scenarios.Server) {
        private ServiceProvider? _provider;

        protected override ValueTask<IServiceProvider> StartHostAsync(ElarionTestDatabase database, CancellationToken ct) {
            var services = new ServiceCollection();
            services.AddLogging();
            if (clock is not null) services.AddSingleton(clock);
            scenarios.AddDatabase(services, database);
            services.AddElarionMigrations(options => options.ApplyOnStartup = false);
            JobStoreRegistration.Add(services, StoreHost.Sql, new JobScript(), runWorker: false);
            WorkflowTestRegistration.Add(services, scenarios._steps);
            _provider = services.BuildServiceProvider();
            return ValueTask.FromResult<IServiceProvider>(_provider);
        }

        protected override async ValueTask StopHostAsync() {
            if (_provider is not null) await _provider.DisposeAsync();
        }
    }

    /// <summary>A store per tenant over the leased catalog, with the workflow store in each tenant's store.</summary>
    private sealed class TenantWorkflowsHost(WorkflowTestHostScenarios scenarios, Action<IServiceCollection>? configure = null)
        : TenantStoreTestFixture(scenarios.Server, "acme", "globex") {
        private ServiceProvider? _provider;

        /// <summary>The host's registrations, which a command builds its own provider from.</summary>
        public IServiceCollection Registrations { get; private set; } = new ServiceCollection();

        protected override ValueTask<IServiceProvider> StartHostAsync(ElarionTestDatabase database, CancellationToken ct) {
            var services = Registrations = TenantHost.Register(s => {
                s.AddLogging();
                scenarios.AddTenantStores(s, database);
                JobStoreRegistration.Add(s, StoreHost.Sql, new JobScript(), runWorker: false);
                WorkflowTestRegistration.Add(s, scenarios._steps);
                configure?.Invoke(s);
            });
            _provider = services.BuildServiceProvider();
            return ValueTask.FromResult<IServiceProvider>(_provider);
        }

        protected override async ValueTask StopHostAsync() {
            if (_provider is not null) await _provider.DisposeAsync();
        }
    }
}
