using Elarion.Sql.Tenancy;
using System.Text.Json;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Jobs;
using Elarion.Queues;
using Elarion.Jobs.Operations;
using Elarion.Sql;
using Elarion.Sql.Sqlite;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Migrations;
using Elarion.Tests.SqlTenancy;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Jobs;

/// <summary>
/// The queue operations of the module Jobs (spec 0082, FR-013 to FR-015, with FR-002, FR-005, FR-006 and FR-012): a
/// paused queue starts nothing on any node while its running jobs go on and enqueues are accepted, a resume starts its
/// due jobs, the pause holds across a restart, and the list answers each queue with its counts, limits and pause. Each
/// test calls the operations through their pipelines, with the host's grants and a recording audit trail.
/// </summary>
public abstract class JobQueueOperationsTests(IJobStoreFixture fixture) : JobStoreTestBase(fixture) {
    private const string Reports = "reports";
    private const string Note = "payment provider maintenance";

    // PostgreSQL keeps microseconds: the times of the stored jobs are whole seconds.
    private static readonly DateTimeOffset LongAgo = new(2026, 6, 1, 14, 0, 0, TimeSpan.Zero);

    private readonly RecordingAuditTrail _trail = new();

    // An operator pauses a queue (P2)

    [Fact]
    public async Task Spec0082_FR014_APausedQueue_StartsNoJob_WhileItsRunningJobGoesOn_AndAnEnqueueIsAccepted() {
        var host = await OperatorHostAsync(running: true);
        var running = Tag();
        Script.On(running, async call => {
            await Script.GateAsync(running, call.Token);
            await call.WriteRowAsync();
            return Result.Success();
        });
        var first = await host.EnqueueAsync(new ReportJob(running));
        await host.WaitForStateAsync(first.Id, JobState.Running);

        var paused = await OkAsync(await CallAsync<PauseQueue, QueueInfo>(host, new PauseQueue { Name = Reports, Note = Note }));
        var waiting = await host.EnqueueAsync(new ReportJob(Tag()));
        Script.Release(running);
        await host.WaitForStateAsync(first.Id, JobState.Succeeded);
        var other = await host.EnqueueAsync(new PlainJob(Tag()));
        await host.WaitForStateAsync(other.Id, JobState.Succeeded);
        await PollsAsync(host);

        paused.PausedAt.Should().NotBeNull();
        paused.PauseNote.Should().Be(Note);
        waiting.Outcome.Should().Be(EnqueueOutcome.Created, "an enqueue into a paused queue is accepted");
        (await host.GetAsync(waiting.Id)).State.Should().Be(JobState.Waiting, Diagnostics());
        (await host.CountBusinessRowsAsync(running)).Should().Be(1, "the job that ran when the queue was paused finished");
    }

    [Fact]
    public async Task Spec0082_FR014_AResumedQueue_StartsItsDueJobs_WithoutWaitingForAPoll() {
        // A poll a minute: only the resume's wake-up starts the job within the test's wait.
        var host = await OperatorHostAsync(running: true,
            configure: static services => services.Configure<QueuesOptions>(static options =>
                options.PollingInterval = TimeSpan.FromMinutes(1)));
        await OkAsync(await CallAsync<PauseQueue, QueueInfo>(host, new PauseQueue { Name = Reports }));
        var polls = host.Worker.Polls;
        var job = await host.EnqueueAsync(new ReportJob(Tag()));
        // The enqueue woke the worker once; the poll it made found the queue paused.
        await Wait.UntilAsync(() => host.Worker.Polls > polls);
        var stillWaiting = (await host.GetAsync(job.Id)).State;

        var resumed = await OkAsync(await CallAsync<ResumeQueue, QueueInfo>(host, new ResumeQueue { Name = Reports }));

        stillWaiting.Should().Be(JobState.Waiting);
        resumed.PausedAt.Should().BeNull();
        resumed.PauseNote.Should().BeNull();
        await host.WaitForStateAsync(job.Id, JobState.Succeeded, TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task Spec0082_FR014_AfterARestartOfTheNodes_TheQueueIsStillPaused() {
        // The node that paused the queue runs no worker: the pause is the store's, not a node's.
        var first = await OperatorHostAsync();
        await OkAsync(await CallAsync<PauseQueue, QueueInfo>(first, new PauseQueue { Name = Reports, Note = Note }));
        var job = await first.EnqueueAsync(new ReportJob(Tag()));

        // A node started afresh, as after a restart or a deployment, on the same store.
        var next = Peer(first, services => JobOperationsTests.ComposeModule(services, _trail));
        await next.StartWorkerAsync();
        await PollsAsync(next);
        var listed = await OkAsync(await CallAsync<ListQueues, QueueList>(next, new ListQueues()));

        (await next.GetAsync(job.Id)).State.Should().Be(JobState.Waiting, Diagnostics());
        var reports = listed.Queues.Single(static queue => queue.Name == Reports);
        reports.PauseNote.Should().Be(Note);
        reports.PausedAt.Should().NotBeNull();
        await OkAsync(await CallAsync<ResumeQueue, QueueInfo>(next, new ResumeQueue { Name = Reports }));
        await next.WaitForStateAsync(job.Id, JobState.Succeeded);
    }

    [Fact]
    public async Task Spec0082_FR014_EveryNode_HonoursAPauseMadeOnAnother() {
        var host = await OperatorHostAsync(running: true);
        var peer = await RunningPeerAsync(host, services => JobOperationsTests.ComposeModule(services, _trail));

        await OkAsync(await CallAsync<PauseQueue, QueueInfo>(host, new PauseQueue { Name = Reports }));
        var jobs = new List<Guid>();
        for (var i = 0; i < 4; i++) jobs.Add((await peer.EnqueueAsync(new ReportJob(Tag()))).Id);
        await PollsAsync(host);
        await PollsAsync(peer);

        foreach (var id in jobs) (await host.GetAsync(id)).State.Should().Be(JobState.Waiting, Diagnostics());
        await OkAsync(await CallAsync<ResumeQueue, QueueInfo>(peer, new ResumeQueue { Name = Reports }));
        foreach (var id in jobs) await host.WaitForStateAsync(id, JobState.Succeeded);
    }

    [Fact]
    public async Task Spec0084_FR016_FR008_TheList_AnswersEachQueuesPriority_AndAQueueOnlyOtherQueuesDeclares() {
        var host = await OperatorHostAsync(configure: static services => {
            TestJobs.AddTiers(services);
            services.Configure<QueuesOptions>(static options => {
                options.ByName[TierJob.Premium] = new QueueOptions { Priority = 10, PerNode = 3 };
                options.ByName[BatchJob.Queue] = new QueueOptions { Priority = -2 };
            });
        });
        await host.EnqueueAsync(new TierJob(Tag()), new JobOptions { Queue = TierJob.Premium });

        var list = await OkAsync(await CallAsync<ListQueues, QueueList>(host, new ListQueues()));

        var queues = list.Queues.ToDictionary(static queue => queue.Name);
        queues.Keys.Should().Contain([TierJob.Queue, TierJob.Premium, BatchJob.Queue]);
        queues[TierJob.Premium].Should().BeEquivalentTo(new QueueInfo {
            Name = TierJob.Premium, Waiting = 1, Running = 0, OldestOverdueAt = queues[TierJob.Premium].OldestOverdueAt,
            PerNode = 3, Priority = 10
        });
        queues[TierJob.Queue].Priority.Should().Be(0, "a queue without a priority of its own has 0");
        queues[BatchJob.Queue].Priority.Should().Be(-2);
    }

    [Fact]
    public async Task Spec0093_FR005_TheList_AnswersEachQueuesWeight_AsTheNodeIsConfigured() {
        var host = await OperatorHostAsync(configure: static services => {
            TestJobs.AddTiers(services);
            services.Configure<QueuesOptions>(static options =>
                options.ByName[TierJob.Premium] = new QueueOptions { Weight = 8 });
        });

        var list = await OkAsync(await CallAsync<ListQueues, QueueList>(host, new ListQueues()));

        var queues = list.Queues.ToDictionary(static queue => queue.Name, static queue => queue.Weight);
        queues[TierJob.Premium].Should().Be(8);
        queues[TierJob.Queue].Should().Be(1, "a queue without a weight of its own has 1");
    }

    [Fact]
    public async Task Spec0084_FR008_APausedTier_HoldsItsJobs_AndTheOtherTierGoesOn_AndTheOtherWayRound() {
        var host = await OperatorHostAsync(running: true, configure: static services => {
            TestJobs.AddTiers(services);
            services.Configure<QueuesOptions>(static options =>
                options.ByName[TierJob.Premium] = new QueueOptions { Priority = 10 });
        });

        foreach (var (paused, going) in new[] { (TierJob.Premium, TierJob.Queue), (TierJob.Queue, TierJob.Premium) }) {
            await OkAsync(await CallAsync<PauseQueue, QueueInfo>(host, new PauseQueue { Name = paused }));
            var held = await host.EnqueueAsync(new TierJob(Tag()), new JobOptions { Queue = paused });
            var goes = await host.EnqueueAsync(new TierJob(Tag()), new JobOptions { Queue = going });

            await host.WaitForStateAsync(goes.Id, JobState.Succeeded);
            await PollsAsync(host);
            (await host.GetAsync(held.Id)).State.Should().Be(JobState.Waiting, Diagnostics());
            await OkAsync(await CallAsync<ResumeQueue, QueueInfo>(host, new ResumeQueue { Name = paused }));
            await host.WaitForStateAsync(held.Id, JobState.Succeeded);
        }
    }

    [Fact]
    public async Task Spec0082_FR013_TheList_HoldsEachQueue_WithItsWaitingAndRunningJobs_ItsOldestOverdueJob_ItsLimitsAndItsPause() {
        var host = await OperatorHostAsync(configure: static services => services.Configure<QueuesOptions>(static options =>
            options.ByName[Reports] = new QueueOptions { PerNode = 2, AcrossNodes = 3 }));
        var future = new DateTimeOffset(DateTime.UtcNow.Year + 1, 1, 1, 0, 0, 0, TimeSpan.Zero);
        await StoreAsync(host, "default", "waiting", LongAgo, count: 3);
        await StoreAsync(host, "default", "waiting", future, count: 2);
        await StoreAsync(host, "default", "running", LongAgo.AddMinutes(-5), count: 1);
        await StoreAsync(host, "default", "failed", LongAgo.AddMinutes(-10), count: 4);
        await StoreAsync(host, "mail", "waiting", future, count: 1);
        await OkAsync(await CallAsync<PauseQueue, QueueInfo>(host, new PauseQueue { Name = "later", Note = Note }));

        var list = await OkAsync(await CallAsync<ListQueues, QueueList>(host, new ListQueues()));

        list.Queues.Select(static queue => queue.Name).Should().Equal(["default", "later", "mail", Reports],
            "the queues of the build's jobs, of the stored waiting and running jobs, and of the pauses, by name");
        var queues = list.Queues.ToDictionary(static queue => queue.Name);
        queues["default"].Should().BeEquivalentTo(new QueueInfo {
            Name = "default", Waiting = 5, Running = 1, OldestOverdueAt = LongAgo
        }, "a failed job counts in neither, and only a waiting job that is due is overdue");
        queues["mail"].Should().BeEquivalentTo(new QueueInfo { Name = "mail", Waiting = 1, Running = 0 });
        queues[Reports].Should().BeEquivalentTo(new QueueInfo {
            Name = Reports, Waiting = 0, Running = 0, PerNode = 2, AcrossNodes = 3
        });
        queues["later"].PauseNote.Should().Be(Note, "a queue no job names yet can be paused");
        queues["later"].PausedAt.Should().NotBeNull();
        queues["later"].Waiting.Should().Be(0);
    }

    [Fact]
    public async Task Spec0082_FR014_PausingAPausedQueue_ReplacesTheNote_AndKeepsTheTimeOfTheFirstPause() {
        var host = await OperatorHostAsync();

        var first = await OkAsync(await CallAsync<PauseQueue, QueueInfo>(host, new PauseQueue { Name = Reports, Note = Note }));
        var second = await OkAsync(await CallAsync<PauseQueue, QueueInfo>(host,
            new PauseQueue { Name = Reports, Note = "still down" }));
        var resumedTwice = await OkAsync(await CallAsync<ResumeQueue, QueueInfo>(host, new ResumeQueue { Name = Reports }));
        var again = await OkAsync(await CallAsync<ResumeQueue, QueueInfo>(host, new ResumeQueue { Name = Reports }));
        var tooLong = await CallAsync<PauseQueue, QueueInfo>(host,
            new PauseQueue { Name = Reports, Note = new string('x', JobsModule.MaxNoteLength + 1) });
        var empty = await CallAsync<PauseQueue, QueueInfo>(host, new PauseQueue { Name = "" });

        second.PauseNote.Should().Be("still down");
        second.PausedAt.Should().Be(first.PausedAt);
        resumedTwice.PausedAt.Should().BeNull();
        again.PausedAt.Should().BeNull("a queue that is not paused stays as it is");
        tooLong.Error.Code.Should().Be(JobsErrors.InvalidRequest);
        empty.Error.Code.Should().Be(JobsErrors.InvalidRequest);
        (await host.ValueAsync<long>($"SELECT count(*) FROM elarion_queue_states WHERE paused_on_utc IS NOT NULL")).Should().Be(0);
    }

    [Fact]
    public async Task Spec0082_FR015_TheWarningOfOverdueJobs_LeavesThePausedQueuesOut() {
        var host = await OperatorHostAsync();
        await StoreAsync(host, Reports, "waiting", LongAgo, count: 1, name: "test.gone-paused");
        await StoreAsync(host, "default", "waiting", LongAgo, count: 1, name: "test.gone-running");
        await OkAsync(await CallAsync<PauseQueue, QueueInfo>(host, new PauseQueue { Name = Reports }));

        await host.StartWorkerAsync();
        string? warning = null;
        await Wait.UntilAsync(() => (warning = host.Logs.Entries
            .Select(static entry => entry.Message)
            .FirstOrDefault(static message => message.Contains("names this application has no handler of", StringComparison.Ordinal)))
            is not null);

        warning.Should().Contain("test.gone-running").And.NotContain("test.gone-paused");
    }

    [Fact]
    public async Task Spec0082_FR002_AUserWithoutThePermission_IsRefused_AndTheQueueIsNotPaused() {
        var host = await OperatorHostAsync();

        var pause = await CallAsync<PauseQueue, QueueInfo>(host, new PauseQueue { Name = Reports }, JobOperationsTests.Viewer);
        var nobody = await CallAsync<ListQueues, QueueList>(host, new ListQueues(), role: "clerk");
        var viewed = await CallAsync<ListQueues, QueueList>(host, new ListQueues(), JobOperationsTests.Viewer);

        pause.Error.Kind.Should().Be(ErrorKind.Forbidden);
        nobody.Error.Kind.Should().Be(ErrorKind.Forbidden, "no role holds a permission of the module until the host grants it");
        viewed.IsSuccess.Should().BeTrue("the set read holds jobs.queues.list");
        viewed.Value.Queues.Should().OnlyContain(static queue => queue.PausedAt == null);
        _trail.Records.Should().Contain(static record => record.Action == JobsModule.PauseQueue
                                                         && record.Outcome == AuditOutcome.Denied);
    }

    [Fact]
    public async Task Spec0082_FR006_WithAnAuditTrail_PauseAndResume_AreRecordedWithTheCallerTheQueueAndTheNote() {
        var host = await OperatorHostAsync();

        await OkAsync(await CallAsync<PauseQueue, QueueInfo>(host, new PauseQueue { Name = Reports, Note = Note }));
        await OkAsync(await CallAsync<ResumeQueue, QueueInfo>(host, new ResumeQueue { Name = Reports }));
        await OkAsync(await CallAsync<ListQueues, QueueList>(host, new ListQueues()));

        _trail.Records.Should().HaveCount(2, "an operation that changes nothing is not recorded");
        var pause = _trail.Records.Single(static record => record.Action == JobsModule.PauseQueue);
        pause.UserId.Should().Be("op-1");
        pause.Module.Should().Be("Jobs");
        pause.ResourceId.Should().Be(Reports);
        pause.Outcome.Should().Be(AuditOutcome.Succeeded);
        pause.Details.Should().Contain("note", Note);
        var resume = _trail.Records.Single(static record => record.Action == JobsModule.ResumeQueue);
        resume.ResourceId.Should().Be(Reports);
        resume.Outcome.Should().Be(AuditOutcome.Succeeded);
    }

    [Fact]
    public async Task Spec0082_FR036_InAStoreTenantsShare_ATenantCannotPauseAQueue_TheSystemScopeCan_AndTheListCountsTheTenantsJobs() {
        var host = await OperatorHostAsync(tenants: true);
        await EnqueueInAsync(host, "acme", new ReportJob(Tag()));
        await EnqueueInAsync(host, "globex", new ReportJob(Tag()));
        await EnqueueInAsync(host, "globex", new ReportJob(Tag()));

        var inTenant = await CallAsync<PauseQueue, QueueInfo>(host, new PauseQueue { Name = Reports }, tenant: "acme");
        var resumeInTenant = await CallAsync<ResumeQueue, QueueInfo>(host, new ResumeQueue { Name = Reports }, tenant: "acme");
        var unpaused = await host.ValueAsync<long>($"SELECT count(*) FROM elarion_queue_states WHERE paused_on_utc IS NOT NULL");
        var bySystem = await OkAsync(await CallAsync<PauseQueue, QueueInfo>(host, new PauseQueue { Name = Reports },
            tenant: SystemCaller));
        var listedByAcme = await OkAsync(await CallAsync<ListQueues, QueueList>(host, new ListQueues(), tenant: "acme"));

        inTenant.Error.Code.Should().Be(JobsErrors.ApplicationWide);
        inTenant.Error.Kind.Should().Be(ErrorKind.Forbidden);
        resumeInTenant.Error.Code.Should().Be(JobsErrors.ApplicationWide);
        unpaused.Should().Be(0, "a tenant's operator must not stop the jobs of the other tenants");
        bySystem.Waiting.Should().Be(3, "in the system scope every job of the store");
        var reports = listedByAcme.Queues.Single(static queue => queue.Name == Reports);
        reports.Waiting.Should().Be(1, "in a tenant that tenant's jobs");
        reports.PausedAt.Should().NotBeNull("the pause is the store's");
    }

    // A node with the module composed as the generated registration composes it, the host's grants and the trail.
    private async Task<JobTestHost> OperatorHostAsync(bool tenants = false, bool running = false,
        Action<IServiceCollection>? configure = null) {
        var host = await HostAsync(configure: services => {
            if (tenants) services.AddElarionTenantScoping();

            JobOperationsTests.ComposeModule(services, _trail);
            configure?.Invoke(services);
        });
        if (running) await host.StartWorkerAsync();

        return host;
    }

    // Waits for a number of polls of the node's worker from now on, each of which would have started a due job of a queue
    // that is not paused.
    private static async Task PollsAsync(JobTestHost host, int polls = 5) {
        var from = host.Worker.Polls;
        await Wait.UntilAsync(() => host.Worker.Polls >= from + polls);
    }

    /// <summary>
    /// Calls an operation through its pipeline as a caller of <paramref name="role"/>, inside <paramref name="tenant"/>
    /// when one is given, or in the system scope for <see cref="JobStoreTestBase.SystemCaller"/>.
    /// </summary>
    private static async Task<Result<TResponse>> CallAsync<TRequest, TResponse>(JobTestHost host, TRequest request,
        string role = JobOperationsTests.Operator, string? tenant = null) {
        await using var scope = host.CreateScope();
        scope.Get<JobOperationsTests.TestCaller>().Role = role;
        using var entered = tenant switch {
            null => null,
            SystemCaller => scope.Get<ITenantContext>().SystemScope(),
            _ => scope.Get<ITenantContext>().Scope(tenant)
        };
        // A caller's call: the way in, which asks who may call (spec 0088, FR-006).
        return await scope.Get<IOperation<TRequest, Result<TResponse>>>().HandleAsync(request, Ct);
    }

    private static Task<T> OkAsync<T>(Result<T> result) {
        result.IsSuccess.Should().BeTrue(result.IsSuccess ? null : $"{result.Error.Code}: {result.Error.Message}");
        return Task.FromResult(result.Value);
    }

    // Stores jobs of a queue in a state as a node leaves them, each due when it was enqueued.
    private static Task StoreAsync(JobTestHost host, string queue, string state, DateTimeOffset due, int count,
        string name = "test.plain") {
        var command = JsonSerializer.Serialize(new PlainJob("stored"), TestJobsJsonContext.Default.PlainJob);
        return StoredJobs.AddAsync(host, [
            .. Enumerable.Range(0, count).Select(index => new StoredJob(Guid.CreateVersion7(), state, due.AddSeconds(index)) {
                Name = name, Queue = queue, Command = command
            })
        ]);
    }
}

/// <summary>The queue operations of the module Jobs on PostgreSQL. Skips when Docker is unavailable.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlJobQueueOperationsTests(PostgreSqlJobStoreFixture fixture)
    : JobQueueOperationsTests(fixture), IClassFixture<PostgreSqlJobStoreFixture>;

/// <summary>The queue operations of the module Jobs on SQLite.</summary>
public sealed class SqliteJobQueueOperationsTests(SqliteJobStoreFixture fixture)
    : JobQueueOperationsTests(fixture), IClassFixture<SqliteJobStoreFixture>;

/// <summary>
/// The module Jobs under a store per tenant (spec 0082, FR-012, FR-014, FR-016): each tenant's store and the tenant
/// catalog have their own queue pauses and schedules, a tenant's operator pauses a queue or a schedule in its own store,
/// and the claim in that store honours a pause while the other tenants' jobs of the queue go on.
/// </summary>
public sealed class JobsModuleTenantStoreTests(SqliteMigrationsFixture fixture) : IClassFixture<SqliteMigrationsFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _catalog = fixture.CreateConnectionString();
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "elarion_tenant_queues_" + Guid.CreateVersion7().ToString("N"));

    [Fact]
    public async Task Spec0082_FR036_UnderAStorePerTenant_ATenantPausesTheQueueInItsStoreOnly_AndNoTenantInTheCatalog() {
        var script = new JobScript { Default = static _ => Task.FromResult(Result.Success()) };
        await using var host = TenantHost.Create(services => {
            services.AddElarionTenantStores(SqliteTenantStores.In(_catalog, _directory));
            services.AddLogging();
            JobStoreRegistration.Add(services, StoreHost.Sql, script);
            JobOperationsTests.ComposeModule(services, new RecordingAuditTrail());
        });
        await host.MigrateAsync(Ct);
        await host.Stores.ProvisionAsync("acme", cancellationToken: Ct);
        await host.Stores.ProvisionAsync("globex", cancellationToken: Ct);

        // The jobs of the catalog are no tenant's (FR-047).
        var refused = await CallAsync<PauseQueue, QueueInfo>(host, null, new PauseQueue { Name = "default" });
        refused.Error.Code.Should().Be(JobsErrors.TenantRequired);
        var acmePaused = await CallAsync<PauseQueue, QueueInfo>(host, "acme", new PauseQueue { Name = "default", Note = "acme" });
        var catalogPaused = await CallAsync<PauseQueue, QueueInfo>(host, null, new PauseQueue { Name = "default" }, JobOperationsTests.Application);
        var acme = await EnqueueAsync(host, "acme");
        var globex = await EnqueueAsync(host, "globex");
        var worker = host.Services.GetRequiredService<QueueWorker>();
        await worker.StartAsync(Ct);
        try {
            await Wait.UntilAsync(async () => await StateAsync(host, "globex", globex) == JobState.Succeeded);
            var polls = worker.Polls;
            await Wait.UntilAsync(() => worker.Polls >= polls + 5);

            acmePaused.IsSuccess.Should().BeTrue("in a store of its own a tenant's queue holds that tenant's jobs only");
            catalogPaused.IsSuccess.Should().BeTrue();
            (await StateAsync(host, "acme", acme)).Should().Be(JobState.Waiting);
            (await PausesAsync(host, "globex")).Should().Be(0);
            (await PausesAsync(host, "acme")).Should().Be(1);
            var listed = await CallAsync<ListQueues, QueueList>(host, "acme", new ListQueues());
            listed.Value.Queues.Single(static queue => queue.Name == "default").PauseNote.Should().Be("acme");
            var catalogList = await CallAsync<ListQueues, QueueList>(host, null, new ListQueues(), JobOperationsTests.Application);
            catalogList.Value.Queues.Should().ContainSingle(static queue => queue.PausedAt != null)
                .Which.PauseNote.Should().BeNull("the catalog's pause is its own");
        }
        finally {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Spec0092_FR020_UnderAStorePerTenant_AHoldHoldsTheQueueOfItsOwnStoreOnly_AndTheTenantEndsIt() {
        var script = new JobScript { Default = static _ => Task.FromResult(Result.Success()) };
        script.On("busy", static call => Task.FromResult(call.Attempt == 1
            ? Result.Failure(AppError.RetryAfter(TimeSpan.FromHours(1), "busy", holdQueue: true))
            : Result.Success()));
        await using var host = TenantHost.Create(services => {
            services.AddElarionTenantStores(SqliteTenantStores.In(_catalog, _directory));
            services.AddLogging();
            JobStoreRegistration.Add(services, StoreHost.Sql, script);
            JobOperationsTests.ComposeModule(services, new RecordingAuditTrail());
        });
        await host.MigrateAsync(Ct);
        await host.Stores.ProvisionAsync("acme", cancellationToken: Ct);
        await host.Stores.ProvisionAsync("globex", cancellationToken: Ct);
        var worker = host.Services.GetRequiredService<QueueWorker>();
        await worker.StartAsync(Ct);
        try {
            await using (var scope = host.Enter("acme"))
                await scope.ServiceProvider.GetRequiredService<IJobs>().EnqueueAsync(new NoTransactionJob("busy"), Ct);
            QueueInfo? held = null;
            await Wait.UntilAsync(async () => (held = (await CallAsync<ListQueues, QueueList>(host, "acme", new ListQueues()))
                .Value.Queues.SingleOrDefault(static queue => queue.HeldUntil != null)) is not null);

            var acme = await EnqueueAsync(host, "acme");
            var globex = await EnqueueAsync(host, "globex");
            await Wait.UntilAsync(async () => await StateAsync(host, "globex", globex) == JobState.Succeeded);
            var polls = worker.Polls;
            await Wait.UntilAsync(() => worker.Polls >= polls + 5);

            held!.Name.Should().Be("default");
            (await StateAsync(host, "acme", acme)).Should().Be(JobState.Waiting);
            var resumed = await CallAsync<ResumeQueue, QueueInfo>(host, "acme", new ResumeQueue { Name = "default" });
            resumed.Value.HeldUntil.Should().BeNull("a tenant's operator ends the hold of its own store");
            await Wait.UntilAsync(async () => await StateAsync(host, "acme", acme) == JobState.Succeeded);
        }
        finally {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Spec0082_FR037_UnderAStorePerTenant_ATenantPausesTheScheduleOfItsOwnStore_AndNoOtherTenantsSchedule() {
        await using var host = TenantHost.Create(services => {
            services.AddElarionTenantStores(SqliteTenantStores.In(_catalog, _directory));
            services.AddLogging();
            JobStoreRegistration.Add(services, StoreHost.Sql, new JobScript(), runWorker: false);
            ScheduleStoreTests.AddScheduled<ScheduledJob>(services, "test.scheduled",
                new JobSchedule { Every = "1h", CreateCommand = static () => new ScheduledJob() });
            JobOperationsTests.ComposeModule(services, new RecordingAuditTrail());
        });
        await host.MigrateAsync(Ct);
        await host.Stores.ProvisionAsync("acme", cancellationToken: Ct);
        await host.Stores.ProvisionAsync("globex", cancellationToken: Ct);

        var paused = await CallAsync<PauseSchedule, ScheduleInfo>(host, "acme",
            new PauseSchedule { Name = "test.scheduled", Note = "acme only" });
        var acme = await CallAsync<ListSchedules, ScheduleList>(host, "acme", new ListSchedules());
        var globex = await CallAsync<ListSchedules, ScheduleList>(host, "globex", new ListSchedules());

        paused.IsSuccess.Should().BeTrue(paused.IsSuccess ? null : paused.Error.Message);
        paused.Value.PauseNote.Should().Be("acme only");
        acme.Value.Schedules.Single().PausedAt.Should().NotBeNull();
        globex.Value.Schedules.Single().PausedAt.Should().BeNull("another tenant's store has a schedule of its own");
    }

    private static async Task<Result<TResponse>> CallAsync<TRequest, TResponse>(TenantHost host, string? tenant,
        TRequest request, string role = JobOperationsTests.Operator) {
        await using var scope = host.Enter(tenant);
        scope.ServiceProvider.GetRequiredService<JobOperationsTests.TestCaller>().Role = role;
        return await scope.ServiceProvider.GetRequiredService<IHandler<TRequest, Result<TResponse>>>()
            .HandleAsync(request, Ct);
    }

    private static async Task<Guid> EnqueueAsync(TenantHost host, string tenant) {
        await using var scope = host.Enter(tenant);
        return (await scope.ServiceProvider.GetRequiredService<IJobs>().EnqueueAsync(new NoTransactionJob(tenant), Ct)).Id;
    }

    private static async Task<JobState?> StateAsync(TenantHost host, string tenant, Guid id) {
        await using var scope = host.Enter(tenant);
        return (await scope.ServiceProvider.GetRequiredService<IJobs>().GetAsync(id, Ct))?.State;
    }

    private static async Task<long> PausesAsync(TenantHost host, string tenant) {
        await using var scope = host.Enter(tenant);
        return await scope.ServiceProvider.GetRequiredService<ISqlSession>()
            .QueryValueAsync<long>($"SELECT count(*) FROM elarion_queue_states WHERE paused_on_utc IS NOT NULL", Ct);
    }
}
