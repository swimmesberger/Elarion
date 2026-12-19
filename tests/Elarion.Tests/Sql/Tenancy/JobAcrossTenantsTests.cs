using System.Collections.Concurrent;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Jobs;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Elarion.Sql.Sqlite;
using Elarion.Sql.Tenancy;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Jobs;
using Elarion.Tests.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.SqlTenancy;

/// <summary>
/// Jobs across tenants under a store per tenant (spec 0070, FR-001 to FR-009): a job of the whole application is kept in
/// the tenant catalog, the application's own store, runs there once in no tenant whatever the state of any tenant, and is
/// invisible to a tenant; the rules of the job store hold for it, with keys that exclude only within one store.
/// </summary>
public abstract class JobAcrossTenantsTests : IAsyncDisposable {
    private const string Across = "test.across";
    private const string AcrossScheduled = "test.across-scheduled";
    private const string TenantScheduled = "test.scheduled";

    private readonly List<TenantHost> _hosts = [];

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected JobScript Script { get; } = new();

    protected abstract bool IsPostgreSql { get; }

    /// <summary>Skips the test when the database is not there.</summary>
    protected abstract void SkipUnlessAvailable();

    /// <summary>A fresh catalog.</summary>
    protected abstract Task<string> CatalogAsync();

    /// <summary>The store per tenant on <paramref name="catalog"/>.</summary>
    protected abstract void AddStores(IServiceCollection services, string catalog);

    [Fact]
    public async Task Spec0070_FR003_AScheduleAcrossTenants_EnqueuesOnce_ForTenTenantsAndTwoWorkers() {
        Script.Default = static _ => Task.FromResult(Result.Success());
        var catalog = await CatalogAsync();
        var first = await NodeAsync(catalog, withSchedules: true);
        var tenants = Enumerable.Range(0, 10).Select(static index => "t" + index).ToArray();
        foreach (var tenant in tenants) await first.Stores.ProvisionAsync(tenant, cancellationToken: Ct);
        var second = Node(catalog, withSchedules: true);

        var workers = new[] { Worker(first), Worker(second) };
        foreach (var worker in workers) await worker.StartAsync(Ct);
        try {
            // Eleven stores and two workers: more time than one store needs, on a loaded database server.
            var timeout = TimeSpan.FromMinutes(2);
            await Wait.UntilAsync(() => Script.CallsOf(AcrossScheduledJob.Scheduled).Count >= 1
                                        && Script.CallsOf(ScheduledJob.Scheduled).Count >= tenants.Length, timeout,
                () => $"across: {Script.CallsOf(AcrossScheduledJob.Scheduled).Count}, "
                      + $"tenants: {Script.CallsOf(ScheduledJob.Scheduled).Count}");
            // More polls of every store by both workers: an interval of an hour enqueues once now, and not again.
            var polls = workers.Select(static worker => worker.Polls).ToArray();
            await Wait.UntilAsync(() => workers[0].Polls > polls[0] + 3 * tenants.Length
                                        && workers[1].Polls > polls[1] + 3 * tenants.Length, timeout,
                () => $"polls: {workers[0].Polls - polls[0]}, {workers[1].Polls - polls[1]}");

            Script.CallsOf(AcrossScheduledJob.Scheduled).Should().ContainSingle()
                .Which.TenantId.Should().BeNull("a job across tenants runs in no tenant");
            // The tenants' own schedule runs once in each store, beside it.
            Script.CallsOf(ScheduledJob.Scheduled).Select(static call => call.TenantId).Should().BeEquivalentTo(tenants);
            (await OwnCountAsync(first, AcrossScheduled)).Should().Be(1);
            (await OwnCountAsync(first, TenantScheduled)).Should().Be(0);
            foreach (var tenant in tenants) {
                (await TenantCountAsync(first, tenant, AcrossScheduled)).Should().Be(0);
                (await TenantCountAsync(first, tenant, TenantScheduled)).Should().Be(1);
            }

            // Every worker looks into the application's own store as one more store.
            workers[0].PollsByStore.Keys.Should().Contain("").And.Contain(tenants);
        }
        finally {
            foreach (var worker in workers) await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Spec0070_FR001_AJobAcrossTenantsEnqueuedInATenant_RunsInNoTenant_InTheApplicationsOwnStore() {
        var host = await ProvisionedAsync("acme", "globex");
        var tag = Tag();
        Script.On(tag, static _ => Task.FromResult(Result.Success()));

        var job = await EnqueueAsync(host, "acme", new AcrossJob(tag));
        await DrainOwnAsync(host);

        Script.CallsOf(tag).Should().ContainSingle().Which.TenantId.Should().BeNull();
        (await InfoAsync(host, null, job.Id))!.State.Should().Be(JobState.Succeeded);
        (await OwnCountAsync(host, Across)).Should().Be(1);
        (await TenantCountAsync(host, "acme", Across)).Should().Be(0);
    }

    [Fact]
    public async Task Spec0070_FR002_ASuspendedTenant_DoesNotStopAJobAcrossTenants() {
        var host = await ProvisionedAsync("acme", "globex");
        await host.Stores.SuspendAsync("acme", Ct);
        var tag = Tag();
        var visited = new ConcurrentBag<string?>();
        Script.On(tag, async call => {
            await call.Services.GetRequiredService<ITenantLoop>().ForEachTenantAsync((services, _) => {
                visited.Add(services.GetRequiredService<ITenantContext>().TenantId);
                return Task.CompletedTask;
            }, cancellationToken: call.Token);
            return Result.Success();
        });

        var job = await EnqueueAsync(host, null, new AcrossJob(tag));
        var worker = Worker(host);
        await worker.StartAsync(Ct);
        try {
            await WaitForStateAsync(host, job.Id, JobState.Succeeded);
        }
        finally {
            await worker.StopAsync(CancellationToken.None);
        }

        visited.Should().BeEquivalentTo(["globex"], "the loop goes through the active tenants");
    }

    [Fact]
    public async Task Spec0070_FR008_TheLoopAcrossTenants_WorksInsideAJobAcrossTenants() {
        var host = await ProvisionedAsync("acme", "globex");
        var tag = Tag();
        var visited = new ConcurrentBag<(string? Tenant, int Contacts)>();
        Script.On(tag, async call => {
            await call.Services.GetRequiredService<ITenantLoop>().ForEachTenantAsync(async (services, token) => {
                var contacts = await services.GetRequiredService<ISqlSession>()
                    .QueryValueAsync<long>($"SELECT count(*) FROM contacts", token);
                visited.Add((services.GetRequiredService<ITenantContext>().TenantId, (int)contacts));
            }, cancellationToken: call.Token);
            return Result.Success();
        });

        await EnqueueAsync(host, "acme", new AcrossJob(tag));
        var reports = await DrainOwnAsync(host);

        reports.Should().ContainSingle().Which.Error.Should().BeNull();
        visited.Select(static v => v.Tenant).Should().BeEquivalentTo("acme", "globex");
        visited.Should().AllSatisfy(static v => v.Contacts.Should().BeGreaterThan(0));
    }

    [Fact]
    public async Task Spec0070_FR008_TheLoopsRefusal_InAScheduledJobOfATenant_NamesAcrossTenants() {
        var refusals = new ConcurrentBag<string>();
        Script.On(ScheduledJob.Scheduled, async call => {
            try {
                await call.Services.GetRequiredService<ITenantLoop>().ForEachTenantAsync(
                    static (_, _) => Task.CompletedTask, cancellationToken: call.Token);
            }
            catch (InvalidOperationException ex) {
                refusals.Add(ex.Message);
            }

            return Result.Success();
        });
        var host = await ProvisionedAsync(true, "acme");
        var worker = Worker(host);
        await worker.StartAsync(Ct);
        try {
            await Wait.UntilAsync(() => !refusals.IsEmpty);
        }
        finally {
            await worker.StopAsync(CancellationToken.None);
        }

        refusals.Should().AllSatisfy(static message => message.Should().Contain("[AcrossTenants]"));
    }

    [Fact]
    public async Task Spec0070_FR005_AnEnqueueInATenantsUnitOfWork_Throws_NamingTheJobAndWhy() {
        var host = await ProvisionedAsync("acme");

        await using (var scope = host.Enter("acme")) {
            await using var unit = await scope.ServiceProvider.GetRequiredService<IUnitOfWork>()
                .BeginAsync(new UnitOfWorkOptions(), Ct);
            var enqueue = async () => await scope.ServiceProvider.GetRequiredService<IJobs>()
                .EnqueueAsync(new AcrossJob(Tag()), Ct);

            (await enqueue.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should()
                .Contain($"'{Across}'").And.Contain("another database").And.Contain("acme");
        }

        // Outside the unit of work the same enqueue goes to the application's own store.
        var outside = await EnqueueAsync(host, "acme", new AcrossJob(Tag()));
        outside.Outcome.Should().Be(EnqueueOutcome.Created);
        (await OwnCountAsync(host, Across)).Should().Be(1);

        // A job of a tenant's store has no store in a scope without a tenant.
        await using (var scope = host.Enter(null)) {
            var enqueue = async () => await scope.ServiceProvider.GetRequiredService<IJobs>()
                .EnqueueAsync(new NoTransactionJob(Tag()), Ct);
            (await enqueue.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should()
                .Contain("'test.no-transaction'").And.Contain("without a tenant");
        }
    }

    [Fact]
    public async Task Spec0070_FR009_JobsAddedBeforeTheStores_WithAJobAcrossTenants_TheWorkerRefusesToStart_SayingWhy() {
        var (host, _) = await JobsFirstAsync(across: true);

        var start = () => Worker(host).StartAsync(Ct);

        (await start.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should()
            .Contain("The job worker cannot start").And.Contain($"'{Across}'").And.Contain(OwnTablesMissing);
    }

    [Fact]
    public async Task Spec0070_FR009_JobsAddedBeforeTheStores_AnEnqueueOfAJobAcrossTenants_Throws_SayingWhy() {
        var (host, catalog) = await JobsFirstAsync(across: true);
        var statements = new CatalogStatements(CatalogKey(catalog));

        var enqueue = () => EnqueueAsync(host, "acme", new AcrossJob(Tag()));

        using (SqlCommandListeners.Add(statements))
            (await enqueue.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should()
                .Contain($"The job '{Across}' cannot be enqueued").And.Contain(OwnTablesMissing);
        statements.Texts.Should().BeEmpty("the refusal sends no statement to the application's own store");
    }

    [Fact]
    public async Task Spec0070_FR009_JobsAddedBeforeTheStores_WithoutAJobAcrossTenants_RunATenantsJob() {
        var (host, _) = await JobsFirstAsync(across: false);
        var tag = Tag();
        Script.On(tag, static _ => Task.FromResult(Result.Success()));

        await Worker(host).StartAsync(Ct);
        try {
            var job = await EnqueueAsync(host, "acme", new NoTransactionJob(tag));

            await Wait.UntilAsync(async () => (await InfoAsync(host, "acme", job.Id))?.State == JobState.Succeeded);
            Script.CallsOf(tag).Should().ContainSingle().Which.TenantId.Should().Be("acme");
        }
        finally {
            await Worker(host).StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Spec0070_FR006_ATenantSeesOnlyItsJobs_AndNoTenantOnlyTheJobsAcrossTenants() {
        var host = await ProvisionedAsync(true, "acme");
        var across = await EnqueueAsync(host, "acme", new AcrossKeepJob(Tag(), "k"));
        var own = await EnqueueAsync(host, "acme", new NoTransactionJob(Tag()));

        // In the tenant: its own job, never the job across tenants.
        (await InfoAsync(host, "acme", across.Id)).Should().BeNull();
        (await InfoAsync(host, "acme", own.Id)).Should().NotBeNull();
        (await CallAsync(host, "acme", jobs => jobs.CancelAsync(across.Id, Ct).AsTask()))
            .Should().Be(JobCancelOutcome.NotFound);
        (await CallAsync(host, "acme", jobs => jobs.RetryAsync(across.Id, Ct).AsTask()))
            .Should().Be(JobRetryOutcome.NotFound);
        (await CallAsync(host, "acme", jobs => jobs.FindWaitingAsync<AcrossKeepJob>("k", Ct).AsTask())).Should().BeNull();
        (await CallAsync(host, "acme", jobs => jobs.CancelWaitingAsync<AcrossKeepJob>("k", Ct).AsTask()))
            .Should().Be(CancelWaitingOutcome.NotFound);
        (await SchedulesAsync(host, "acme")).Should().Equal(TenantScheduled);
        (await CallSchedulesAsync(host, "acme", schedules => schedules.GetAsync(AcrossScheduled, Ct).AsTask()))
            .Should().BeNull();
        (await CallSchedulesAsync(host, "acme", schedules => schedules.PauseAsync(AcrossScheduled, null, Ct).AsTask()))
            .Should().BeFalse();

        // In no tenant: only the jobs across tenants.
        (await InfoAsync(host, null, own.Id)).Should().BeNull();
        (await InfoAsync(host, null, across.Id))!.State.Should().Be(JobState.Waiting);
        (await CallAsync(host, null, jobs => jobs.FindWaitingAsync<AcrossKeepJob>("k", Ct).AsTask()))!.Id
            .Should().Be(across.Id);
        (await SchedulesAsync(host, null)).Should().Equal(AcrossScheduled);
        (await CallSchedulesAsync(host, null, schedules => schedules.PauseAsync(AcrossScheduled, "held", Ct).AsTask()))
            .Should().BeTrue();
        (await CallSchedulesAsync(host, null, schedules => schedules.GetAsync(AcrossScheduled, Ct).AsTask()))!.PauseNote
            .Should().Be("held");
        (await CallAsync(host, null, jobs => jobs.CancelWaitingAsync<AcrossKeepJob>("k", Ct).AsTask()))
            .Should().Be(CancelWaitingOutcome.Cancelled);
        (await InfoAsync(host, null, across.Id))!.State.Should().Be(JobState.Cancelled);
        (await CallAsync(host, null, jobs => jobs.RetryAsync(across.Id, Ct).AsTask()))
            .Should().Be(JobRetryOutcome.Waiting);
    }

    [Fact]
    public async Task Spec0070_FR007_AJobAcrossTenantsThatFails_IsRetried_AndOneThatKeeps_KeepsItsWaitingJob() {
        var host = await ProvisionedAsync("acme");
        var tag = Tag();
        Script.On(tag, static call => Task.FromResult(call.Attempt == 1
            ? Result.Failure(AppError.Internal("first attempt fails", "test.fail"))
            : Result.Success()));

        var job = await EnqueueAsync(host, null, new AcrossRetryJob(tag));
        var kept = await EnqueueAsync(host, "acme", new AcrossKeepJob(Tag(), "same"));
        var again = await EnqueueAsync(host, "acme", new AcrossKeepJob(Tag(), "same"));
        var once = await EnqueueAsync(host, null, new AcrossJob(Tag()), new JobOptions { OnceKey = "o" });
        var repeated = await EnqueueAsync(host, "acme", new AcrossJob(Tag()), new JobOptions { OnceKey = "o" });

        again.Outcome.Should().Be(EnqueueOutcome.Kept);
        again.Id.Should().Be(kept.Id);
        repeated.Outcome.Should().Be(EnqueueOutcome.AlreadyEnqueued);
        repeated.Id.Should().Be(once.Id);

        var worker = Worker(host);
        await worker.StartAsync(Ct);
        try {
            var done = await WaitForStateAsync(host, job.Id, JobState.Succeeded);
            done.Attempts.Should().Be(2);
            Script.CallsOf(tag).Should().HaveCount(2);
        }
        finally {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Spec0070_FR007_AJobAcrossTenantsOfACrashedNode_RunsAgainOnAnother() {
        var catalog = await CatalogAsync();
        var first = await NodeAsync(catalog);
        await first.Stores.ProvisionAsync("acme", cancellationToken: Ct);
        var tag = Tag();
        Script.On(tag, async call => {
            if (call.Attempt == 1) await Script.GateAsync(tag, CancellationToken.None);
            return Result.Success();
        });

        var job = await EnqueueAsync(first, "acme", new AcrossJob(tag));
        var dying = Worker(first);
        await dying.StartAsync(Ct);
        await Wait.UntilAsync(() => Script.CallsOf(tag).Count == 1);
        dying.Crash();

        var second = Node(catalog);
        var survivor = Worker(second);
        await survivor.StartAsync(Ct);
        try {
            var done = await WaitForStateAsync(second, job.Id, JobState.Succeeded);
            done.Attempts.Should().Be(2);
        }
        finally {
            Script.ReleaseAll();
            await survivor.StopAsync(CancellationToken.None);
            await dying.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Spec0070_FR007_AKeyExcludesOnlyJobsOfTheSameStore() {
        var host = await ProvisionedAsync("acme");
        var tenantTag = Tag();
        var acrossTag = Tag();
        var secondTag = Tag();
        foreach (var gated in new[] { tenantTag, acrossTag, secondTag })
            Script.On(gated, async _ => {
                await Script.GateAsync(gated, CancellationToken.None);
                return Result.Success();
            });

        // One key, "item:k", in a tenant's store and in the application's own: both run at once.
        await EnqueueAsync(host, "acme", new KeyedJob(tenantTag, "k"));
        var across = await EnqueueAsync(host, null, new AcrossKeyedJob(acrossTag, "k"));
        var worker = Worker(host);
        await worker.StartAsync(Ct);
        try {
            await Wait.UntilAsync(() => Script.CallsOf(tenantTag).Count == 1 && Script.CallsOf(acrossTag).Count == 1);

            // A second job of the key in the own store waits for the first.
            var second = await EnqueueAsync(host, null, new AcrossKeyedJob(secondTag, "k"));
            var polls = worker.Polls;
            await Wait.UntilAsync(() => worker.Polls > polls + 10);
            Script.CallsOf(secondTag).Should().BeEmpty();

            Script.Release(acrossTag);
            await WaitForStateAsync(host, across.Id, JobState.Succeeded);
            await Wait.UntilAsync(() => Script.CallsOf(secondTag).Count == 1);
            Script.Release(secondTag);
            await WaitForStateAsync(host, second.Id, JobState.Succeeded);
        }
        finally {
            Script.ReleaseAll();
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Spec0070_FR007_TheLimitOfANode_CountsTheRunsOfEveryStore() {
        var host = await ProvisionedAsync(services => services.PostConfigure<JobsOptions>(static options =>
            options.MaxConcurrentJobs = 1), false, "acme");
        var tenantTag = Tag();
        var acrossTag = Tag();
        Script.On(tenantTag, async _ => {
            await Script.GateAsync(tenantTag, CancellationToken.None);
            return Result.Success();
        });
        Script.On(acrossTag, static _ => Task.FromResult(Result.Success()));

        var tenantJob = await EnqueueAsync(host, "acme", new NoTransactionJob(tenantTag));
        var worker = Worker(host);
        await worker.StartAsync(Ct);
        try {
            await Wait.UntilAsync(() => Script.CallsOf(tenantTag).Count == 1);
            var across = await EnqueueAsync(host, null, new AcrossJob(acrossTag));
            var polls = worker.Polls;
            await Wait.UntilAsync(() => worker.Polls > polls + 10);
            Script.CallsOf(acrossTag).Should().BeEmpty("the node's one place is taken by the tenant's job");

            Script.Release(tenantTag);
            await WaitForStateAsync(host, across.Id, JobState.Succeeded);
            (await InfoAsync(host, "acme", tenantJob.Id))!.State.Should().Be(JobState.Succeeded);
        }
        finally {
            Script.ReleaseAll();
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Spec0070_FR007_ThePurge_DeletesTheEndedJobsAcrossTenants() {
        var host = await ProvisionedAsync("acme");
        Script.Default = static _ => Task.FromResult(Result.Success());
        var job = await EnqueueAsync(host, null, new AcrossJob(Tag()), new JobOptions { OnceKey = "purged" });
        await DrainOwnAsync(host);

        var loop = host.Services.GetRequiredService<IStoreLoop>();
        JobStoreWorker store;
        await using (var scope = loop.OwnStore.CreateAsyncScope())
            store = new JobStoreWorker("", loop.OwnStore,
                await JobStatements.ProviderOfAsync(scope.ServiceProvider.GetRequiredService<ISqlSession>(), Ct),
                JobTables.Own);
        var purged = await store.PurgeAsync(DateTimeOffset.UtcNow.AddDays(1), TimeSpan.Zero, TimeSpan.Zero, Ct);

        purged.Should().BeGreaterThan(0);
        (await InfoAsync(host, null, job.Id)).Should().BeNull();
        // The once-key went with its job: the key takes a new enqueue.
        (await EnqueueAsync(host, null, new AcrossJob(Tag()), new JobOptions { OnceKey = "purged" })).Outcome
            .Should().Be(EnqueueOutcome.Created);
    }

    [Fact]
    public async Task Spec0070_TheHintOfAJobAcrossTenants_NamesTheApplicationsOwnStore() {
        var hints = new RecordingHints();
        var host = await ProvisionedAsync(services => services.AddSingleton<ISqlHints>(hints), false, "acme");

        await EnqueueAsync(host, "acme", new AcrossJob(Tag()));
        await EnqueueAsync(host, "acme", new NoTransactionJob(Tag()));

        // The application's own store is the empty store, which no tenant's id can be.
        hints.Sent.Should().Equal($"{JobHints.Channel}:/default", $"{JobHints.Channel}:acme/default");
        JobHints.TryRead(JobHints.Name("", "default"), out var store, out var queue).Should().BeTrue();
        store.Should().BeEmpty();
        queue.Should().Be("default");
    }

    [Fact]
    public async Task Spec0070_AWorkerWokenForTheApplicationsOwnStore_LooksIntoThatStoreOnly() {
        // No poll by the clock, and no listening for hints, whose start would look into every store once more.
        var host = await ProvisionedAsync(services => services.PostConfigure<JobsOptions>(static options => {
            options.PollingInterval = TimeSpan.FromHours(1);
            options.WakeOtherNodes = false;
        }), false, "acme", "globex");
        var worker = Worker(host);
        await worker.StartAsync(Ct);
        try {
            // The first poll goes through every store.
            await Wait.UntilAsync(() => worker.PollsByStore.Count == 3);
            var before = worker.PollsByStore;

            worker.Hinted(JobHints.Name("", "default"));
            await Wait.UntilAsync(() => worker.PollsByStore[""] > before[""]);

            var after = worker.PollsByStore;
            after["acme"].Should().Be(before["acme"]);
            after["globex"].Should().Be(before["globex"]);
        }
        finally {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    public async ValueTask DisposeAsync() {
        Script.ReleaseAll();
        foreach (var host in _hosts) await host.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    // A node of a store per tenant on the catalog, with the test jobs and the jobs across tenants.
    // A host that adds the job store before the stores: it learns of no store per tenant, so it registers no tables for
    // the application's own store.
    [Fact]
    public async Task Spec0082_FR022_UnderAStorePerTenant_AReportTheTimerWrites_LandsInTheTenantsStore() {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero));
        var host = await ProvisionedAsync(services => services.AddSingleton<TimeProvider>(clock), false, "acme", "globex");
        var tag = Tag();

        var id = await TimerWritesAsync(host, clock, "acme", new NoTransactionJob(tag), tag);

        (await InfoAsync(host, "globex", id)).Should().BeNull("the other tenant's store has no such job");
    }

    [Fact]
    public async Task Spec0082_FR022_AReportTheTimerWrites_ForAJobAcrossTenants_LandsInTheApplicationsOwnStore() {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero));
        var host = await ProvisionedAsync(services => services.AddSingleton<TimeProvider>(clock), false, "acme");
        var tag = Tag();

        await TimerWritesAsync(host, clock, null, new AcrossJob(tag), tag);
    }

    // The job reports twice and waits: the first report is written by the call, the second is held back by the throttle
    // and written by the timer once the clock passed the interval. The timer runs without the tenant of the job's call
    // (its callback does not flow the execution context): the store it writes to is the run's, read back in the tenant.
    private async Task<Guid> TimerWritesAsync<TCommand>(TenantHost host, FakeTimeProvider clock, string? tenant,
        TCommand command, string tag) where TCommand : class, ITestJob {
        var reported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Script.On(tag, async call => {
            await call.Context.ReportAsync(10, "by the call", call.Token);
            await call.Context.ReportAsync(60, "by the timer", call.Token);
            reported.TrySetResult();
            await Script.GateAsync(tag, call.Token);
            return Result.Success();
        });
        var job = await EnqueueAsync(host, tenant, command);
        var worker = Worker(host);
        await worker.StartAsync(Ct);
        try {
            await reported.Task.WaitAsync(Wait.Default, Ct);
            (await InfoAsync(host, tenant, job.Id))!.Progress!.Text.Should().Be("by the call");

            clock.Advance(IJobContext.ProgressInterval);

            await Wait.UntilAsync(async () => (await InfoAsync(host, tenant, job.Id))?.Progress?.Text == "by the timer",
                describe: () => "no write of the timer reached the store");
            var running = (await InfoAsync(host, tenant, job.Id))!;
            running.State.Should().Be(JobState.Running, "the handler still waits: only the timer wrote");
            running.Progress!.Percent.Should().Be(60);
            Script.Release(tag);
            await Wait.UntilAsync(async () => (await InfoAsync(host, tenant, job.Id))?.State == JobState.Succeeded);
            return job.Id;
        }
        finally {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    private async Task<(TenantHost Host, string Catalog)> JobsFirstAsync(bool across) {
        SkipUnlessAvailable();
        var catalog = await CatalogAsync();
        var host = TenantHost.Create(services => {
            services.AddLogging();
            JobStoreRegistration.Add(services, StoreHost.Sql, Script);
            if (across) TestJobs.AddAcross(services);
            AddStores(services, catalog);
        });
        _hosts.Add(host);
        await host.MigrateAsync(Ct);
        await host.Stores.ProvisionAsync("acme", cancellationToken: Ct);
        return (host, catalog);
    }

    // What names the catalog's database in a connection string: its database on PostgreSQL, its file on SQLite.
    private string CatalogKey(string catalog) {
        return IsPostgreSql
            ? new Npgsql.NpgsqlConnectionStringBuilder(catalog).Database!
            : new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(catalog).DataSource;
    }

    // The statements sent on one database, from every test of the process.
    private sealed class CatalogStatements(string key) : ISqlCommandListener {
        public ConcurrentQueue<string> Texts { get; } = new();

        public void OnCommand(System.Data.Common.DbCommand command) {
            if (command.Connection?.ConnectionString.Contains(key, StringComparison.Ordinal) == true)
                Texts.Enqueue(command.CommandText);
        }
    }

    private TenantHost Node(string catalog, bool withSchedules = false, Action<IServiceCollection>? configure = null) {
        var host = TenantHost.Create(services => {
            AddStores(services, catalog);
            services.AddLogging();
            JobStoreRegistration.Add(services, StoreHost.Sql, Script);
            TestJobs.AddAcross(services);
            if (withSchedules) {
                ScheduleStoreTests.AddScheduled<ScheduledJob>(services, TenantScheduled,
                    new JobSchedule { Every = "1h", CreateCommand = static () => new ScheduledJob() });
                TestJobs.Add<AcrossScheduledJob>(services, AcrossScheduled, static d => d with {
                    OwnStore = true,
                    Key = static _ => AcrossScheduled,
                    Schedule = new JobSchedule { Every = "1h", CreateCommand = static () => new AcrossScheduledJob() }
                }, transactional: false);
            }

            configure?.Invoke(services);
        });
        _hosts.Add(host);
        return host;
    }

    private async Task<TenantHost> NodeAsync(string catalog, bool withSchedules = false,
        Action<IServiceCollection>? configure = null) {
        var host = Node(catalog, withSchedules, configure);
        await host.MigrateAsync(Ct);
        return host;
    }

    private Task<TenantHost> ProvisionedAsync(params string[] tenants) {
        return ProvisionedAsync(null, false, tenants);
    }

    private Task<TenantHost> ProvisionedAsync(bool withSchedules, params string[] tenants) {
        return ProvisionedAsync(null, withSchedules, tenants);
    }

    private async Task<TenantHost> ProvisionedAsync(Action<IServiceCollection>? configure, bool withSchedules,
        params string[] tenants) {
        SkipUnlessAvailable();
        var host = await NodeAsync(await CatalogAsync(), withSchedules, configure);
        foreach (var tenant in tenants) await host.Stores.ProvisionAsync(tenant, cancellationToken: Ct);
        return host;
    }

    private const string OwnTablesMissing =
        "The application's own store has no job tables: the job store adds them when the host keeps a store per tenant, "
        + "and it was added before the stores. Add the stores first";

    private static JobWorker Worker(TenantHost host) {
        return host.Services.GetRequiredService<JobWorker>();
    }

    private static string Tag() {
        return Guid.CreateVersion7().ToString("N");
    }

    private static async Task<EnqueuedJob> EnqueueAsync<TCommand>(TenantHost host, string? tenant, TCommand command,
        JobOptions? options = null) where TCommand : class, ITestJob {
        await using var scope = host.Enter(tenant);
        return await scope.ServiceProvider.GetRequiredService<IJobs>().EnqueueAsync(command, options ?? new JobOptions(), Ct);
    }

    private static async Task<T> CallAsync<T>(TenantHost host, string? tenant, Func<IJobs, Task<T>> call) {
        await using var scope = host.Enter(tenant);
        return await call(scope.ServiceProvider.GetRequiredService<IJobs>());
    }

    private static async Task<T> CallSchedulesAsync<T>(TenantHost host, string? tenant, Func<ISchedules, Task<T>> call) {
        await using var scope = host.Enter(tenant);
        return await call(scope.ServiceProvider.GetRequiredService<ISchedules>());
    }

    private static async Task<List<string>> SchedulesAsync(TenantHost host, string? tenant) {
        var list = await CallSchedulesAsync(host, tenant, schedules => schedules.ListAsync(Ct).AsTask());
        return [.. list.Select(static schedule => schedule.Name)];
    }

    private static Task<JobInfo?> InfoAsync(TenantHost host, string? tenant, Guid id) {
        return CallAsync(host, tenant, jobs => jobs.GetAsync(id, Ct).AsTask());
    }

    // A job across tenants, read in no tenant.
    private static async Task<JobInfo> WaitForStateAsync(TenantHost host, Guid id, JobState state) {
        JobInfo? info = null;
        await Wait.UntilAsync(async () => (info = await InfoAsync(host, null, id)) is { } read && read.State == state);
        return info!;
    }

    // The due jobs of the application's own store, run by the drain of the test support on the host's worker, which is
    // not started: the host's scopes, in no tenant, reach that store.
    private static Task<IReadOnlyList<JobAttemptReport>> DrainOwnAsync(TenantHost host) {
        return Worker(host).DrainAsync(host.Services.GetRequiredService<IServiceScopeFactory>(), 20, Ct);
    }

    private static async Task<long> OwnCountAsync(TenantHost host, string name) {
        await using var scope = host.Services.GetRequiredService<IStoreLoop>().OwnStore.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ISqlSession>()
            .QueryValueAsync<long>($"SELECT count(*) FROM elarion_catalog_jobs WHERE name = {name}", Ct);
    }

    private static async Task<long> TenantCountAsync(TenantHost host, string tenant, string name) {
        await using var scope = host.Enter(tenant);
        return await scope.ServiceProvider.GetRequiredService<ISqlSession>()
            .QueryValueAsync<long>($"SELECT count(*) FROM elarion_jobs WHERE name = {name}", Ct);
    }

    private sealed class RecordingHints : ISqlHints {
        private readonly ConcurrentQueue<string> _sent = new();

        public IReadOnlyList<string> Sent => [.. _sent];

        public void Send(string channel, string name) {
            _sent.Enqueue(channel + ":" + name);
        }

        public IAsyncDisposable Listen(string channel, ISqlHintListener listener) {
            return new Nothing();
        }

        private sealed class Nothing : IAsyncDisposable {
            public ValueTask DisposeAsync() {
                return ValueTask.CompletedTask;
            }
        }
    }
}

[Trait("Category", "Integration")]
public sealed class PostgreSqlJobAcrossTenantsTests(PostgreSqlMigrationsFixture fixture)
    : JobAcrossTenantsTests, IClassFixture<PostgreSqlMigrationsFixture> {
    protected override bool IsPostgreSql => true;

    protected override void SkipUnlessAvailable() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
    }

    protected override Task<string> CatalogAsync() {
        SkipUnlessAvailable();
        return fixture.CreateDatabaseAsync(Ct);
    }

    protected override void AddStores(IServiceCollection services, string catalog) {
        services.AddElarionPostgreSqlTenantStores(catalog);
    }
}

public sealed class SqliteJobAcrossTenantsTests(SqliteMigrationsFixture fixture)
    : JobAcrossTenantsTests, IClassFixture<SqliteMigrationsFixture> {
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "elarion_jobs_across_" + Guid.CreateVersion7().ToString("N"));

    protected override bool IsPostgreSql => false;

    protected override void SkipUnlessAvailable() {
    }

    protected override Task<string> CatalogAsync() {
        return Task.FromResult(fixture.CreateConnectionString());
    }

    protected override void AddStores(IServiceCollection services, string catalog) {
        services.AddElarionSqliteTenantStores(catalog, _directory);
    }
}

/// <summary>
/// Jobs across tenants on a host with one database (spec 0070, FR-001): the job is stored without a tenant and runs in
/// none, whatever scope enqueued it, with tenant labels on the one database and without tenancy alike; nothing else of
/// the store changes.
/// </summary>
public abstract class JobAcrossTenantsOneDatabaseTests(IJobStoreFixture fixture) : JobStoreTestBase(fixture) {
    [Fact]
    public async Task Spec0070_FR001_WithTenantLabelsOnOneDatabase_AJobAcrossTenantsEnqueuedInATenant_RunsInNoTenant() {
        var host = await HostAsync(configure: static services => {
            services.AddSingleton<ITenantResolver, NoTenantResolver>();
            services.AddElarionTenantScoping();
            TestJobs.AddAcross(services);
        });
        var tag = Tag();
        Script.On(tag, static _ => Task.FromResult(Result.Success()));

        var job = await EnqueueInAsync(host, "acme", new AcrossJob(tag));
        var plain = await EnqueueInAsync(host, "acme", new NoTransactionJob(tag + "-plain"));
        Script.On(tag + "-plain", static _ => Task.FromResult(Result.Success()));
        await host.StartWorkerAsync();

        await host.WaitForStateAsync(job.Id, JobState.Succeeded);
        await host.WaitForStateAsync(plain.Id, JobState.Succeeded);
        Script.CallsOf(tag).Should().ContainSingle().Which.TenantId.Should().BeNull();
        Script.CallsOf(tag + "-plain").Should().ContainSingle().Which.TenantId.Should().Be("acme");
        // Stored without a label: a call in the tenant does not see it (spec 0068, FR-051), one in no tenant does.
        (await CallAsAsync(host, "acme", jobs => jobs.GetAsync(job.Id, Ct).AsTask())).Should().BeNull();
        (await CallAsAsync(host, "", jobs => jobs.GetAsync(job.Id, Ct).AsTask())).Should().NotBeNull();
    }

    [Fact]
    public async Task Spec0070_FR001_WithoutTenancy_AJobAcrossTenants_RunsAsAnyOther() {
        var host = await RunningHostAsync(configure: static services => TestJobs.AddAcross(services));
        var tag = Tag();
        Script.On(tag, static _ => Task.FromResult(Result.Success()));

        var job = await host.EnqueueAsync(new AcrossJob(tag), new JobOptions { OnceKey = "once" });
        var again = await host.EnqueueAsync(new AcrossJob(tag), new JobOptions { OnceKey = "once" });

        again.Outcome.Should().Be(EnqueueOutcome.AlreadyEnqueued);
        (await host.WaitForStateAsync(job.Id, JobState.Succeeded)).Attempts.Should().Be(1);
        Script.CallsOf(tag).Should().ContainSingle().Which.TenantId.Should().BeNull();
    }
}

[Trait("Category", "Integration")]
public sealed class PostgreSqlJobAcrossTenantsOneDatabaseTests(PostgreSqlJobStoreFixture fixture)
    : JobAcrossTenantsOneDatabaseTests(fixture), IClassFixture<PostgreSqlJobStoreFixture>;

public sealed class SqliteJobAcrossTenantsOneDatabaseTests(SqliteJobStoreFixture fixture)
    : JobAcrossTenantsOneDatabaseTests(fixture), IClassFixture<SqliteJobStoreFixture>;

/// <summary>
/// Jobs stay simple without tenants (spec 0070, FR-015): no public member of the job contracts names a tenant, and the job
/// store references no tenancy package.
/// </summary>
public sealed class JobContractsNameNoTenantTests {
    [Fact]
    public void Spec0070_FR015_NoPublicMemberOfTheJobContracts_NamesATenant() {
        var contracts = typeof(JobAttribute).Assembly.GetExportedTypes()
            .Where(static type => type.Namespace == typeof(JobAttribute).Namespace)
            .Concat(typeof(JobsOptions).Assembly.GetExportedTypes())
            .ToList();
        contracts.Should().Contain([typeof(JobAttribute), typeof(IJobs), typeof(JobOptions), typeof(ScheduleAttribute)]);

        var named = contracts
            .SelectMany(static type => type
                .GetMembers(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance
                            | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.DeclaredOnly)
                .Select(member => $"{type.Name}.{member.Name}")
                .Prepend(type.Name))
            .Where(static name => name.Contains("Tenant", StringComparison.OrdinalIgnoreCase))
            .ToList();

        named.Should().BeEmpty();
    }

    [Fact]
    public void Spec0070_FR015_TheJobStore_ReferencesNoTenancyPackage() {
        typeof(JobsOptions).Assembly.GetReferencedAssemblies().Select(static name => name.Name)
            .Should().NotContain(static name => name!.Contains("Tenancy", StringComparison.OrdinalIgnoreCase));
    }
}
