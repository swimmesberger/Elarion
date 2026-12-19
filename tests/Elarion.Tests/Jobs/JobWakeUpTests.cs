using System.Diagnostics;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Pipeline;
using Elarion.Jobs;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.SqlTenancy;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Elarion.Tests.Jobs;

/// <summary>
/// A commit wakes the workers of other nodes on PostgreSQL (spec 0073, FR-010 to FR-014): a node that commits a due job
/// it cannot start sends a hint after the commit, the workers of the other nodes look at once instead of at their next
/// poll, a lost hint costs a polling interval and no job, and a node holds one connection for it whatever its stores.
/// </summary>
[Trait("Category", "Integration")]
public sealed class JobWakeUpTests(PostgreSqlJobStoreFixture fixture)
    : JobStoreTestBase(fixture), IClassFixture<PostgreSqlJobStoreFixture> {
    // A worker that would wait a minute for its next poll: a job that starts within seconds was woken.
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);

    // Well below the minute of the slow worker's polling interval, and generous for a loaded machine.
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(20);

    [Theory]
    [InlineData(StoreHost.Sql)]
    [InlineData(StoreHost.EntityFrameworkCore)]
    public async Task Spec0073_FR010_ANodeWithoutAWorkerCommitsADueJob_AndANodeThatPollsEveryMinuteStartsItAtOnce(
        StoreHost kind) {
        var web = await HostAsync(kind);
        var worker = await RunningPeerAsync(web, SlowPolling);
        await ListeningAsync(worker);
        await using var wire = await WireAsync(web);
        var tag = Tag();

        var started = Stopwatch.StartNew();
        var job = await EnqueueInUnitAsync(web, new PlainJob(tag));
        await worker.WaitForStateAsync(job.Id, JobState.Succeeded, Soon);

        started.Elapsed.Should().BeLessThan(Minute / 2, Diagnostics());
        Sent(web).Should().Be(1);
        worker.Worker.HintsTaken.Should().BeGreaterThanOrEqualTo(1);
        // What goes over the wire: the store (none on one database) and the queue.
        (await wire.NextAsync()).Should().Be((JobHints.Channel, "/default"));
    }

    [Fact]
    public async Task Spec0073_FR010_ANodeWithoutAFreePlace_WakesAnotherNode() {
        var busy = await RunningHostAsync(configure: static services =>
            services.Configure<JobsOptions>(o => o.MaxConcurrentJobs = 1));
        var holding = Tag();
        Script.On(holding, async call => {
            await Script.GateAsync(holding, call.Token);
            return Result.Success();
        });
        var held = await busy.EnqueueAsync(new PlainJob(holding));
        await busy.WaitForStateAsync(held.Id, JobState.Running);
        var other = await RunningPeerAsync(busy, SlowPolling);
        await ListeningAsync(other);
        var tag = Tag();

        var job = await busy.EnqueueAsync(new PlainJob(tag));
        await other.WaitForStateAsync(job.Id, JobState.Succeeded, Soon);

        // The first job found a free place on its own node and sent nothing; the second found none.
        Sent(busy).Should().Be(1);
        other.Worker.HintsTaken.Should().BeGreaterThanOrEqualTo(1);
        // The busy node heard its own hint and stayed asleep: it had no place.
        busy.Worker.HintsTaken.Should().Be(0);
        Script.Release(holding);
    }

    [Fact]
    public async Task Spec0073_FR010_ANodeWhoseOwnWorkerStartsTheJob_SendsNoHint() {
        var node = await RunningHostAsync();
        var other = await RunningPeerAsync(node, SlowPolling);
        await ListeningAsync(other);
        var tag = Tag();

        var jobs = new List<Guid>();
        for (var index = 0; index < 5; index++) jobs.Add((await EnqueueInUnitAsync(node, new PlainJob(tag))).Id);
        foreach (var id in jobs) await node.WaitForStateAsync(id, JobState.Succeeded);

        Sent(node).Should().Be(0);
        Hints(node).Statements.Should().Be(0);
        other.Worker.HintsTaken.Should().Be(0);
    }

    [Fact]
    public async Task Spec0073_FR010_AJobThatIsDueLater_SendsNoHint() {
        var web = await HostAsync();
        var worker = await RunningPeerAsync(web, SlowPolling);
        await ListeningAsync(worker);

        await EnqueueInUnitAsync(web, new PlainJob(Tag()), new JobOptions { Delay = TimeSpan.FromHours(1) });
        await web.EnqueueAsync(new PlainJob(Tag()), new JobOptions { DueAt = DateTimeOffset.UtcNow.AddMinutes(5) });

        Sent(web).Should().Be(0);
        Hints(web).Statements.Should().Be(0);
    }

    [Fact]
    public async Task Spec0073_FR010_ARollback_SendsNoHint_AndACommitSendsItOnlyAfterTheCommit() {
        var web = await HostAsync();

        await using (var scope = web.CreateScope()) {
            await using var unit = await scope.UnitOfWork.BeginAsync(new UnitOfWorkOptions(), Ct);
            await scope.Get<IJobs>().EnqueueAsync(new PlainJob(Tag()), Ct);
            await unit.RollbackAsync(Ct);
        }

        // A nested unit of work that rolls back to its savepoint takes its job with it; the outer one commits.
        await using (var scope = web.CreateScope()) {
            await using var outer = await scope.UnitOfWork.BeginAsync(new UnitOfWorkOptions(), Ct);
            await using (var nested = await scope.UnitOfWork.BeginAsync(new UnitOfWorkOptions(), Ct)) {
                await scope.Get<IJobs>().EnqueueAsync(new PlainJob(Tag()), Ct);
                await nested.RollbackAsync(Ct);
            }

            await outer.CommitAsync(Ct);
        }

        Sent(web).Should().Be(0);

        await using (var scope = web.CreateScope()) {
            await using var unit = await scope.UnitOfWork.BeginAsync(new UnitOfWorkOptions(), Ct);
            await scope.Get<IJobs>().EnqueueAsync(new PlainJob(Tag()), Ct);
            Sent(web).Should().Be(0);
            await unit.CommitAsync(Ct);
        }

        Sent(web).Should().Be(1);
    }

    [Fact]
    public async Task Spec0073_FR010_AHintNamesTheQueue_AndANodeWithoutAPlaceForItStaysAsleep() {
        var web = await HostAsync();
        var noReports = await RunningPeerAsync(web, static services => {
            SlowPolling(services);
            services.Configure<JobsOptions>(o => o.Queues["reports"] = new JobQueueOptions { PerNode = 0 });
        });
        var reports = await RunningPeerAsync(web, SlowPolling);
        await ListeningAsync(noReports);
        await ListeningAsync(reports);

        var job = await web.EnqueueAsync(new ReportJob(Tag()));
        await reports.WaitForStateAsync(job.Id, JobState.Succeeded, Soon);

        noReports.Worker.HintsTaken.Should().Be(0);
        reports.Worker.HintsTaken.Should().BeGreaterThanOrEqualTo(1);
    }

    [Fact]
    public async Task Spec0084_FR008_AJobOfAQueueOnlyOtherQueuesDeclares_OnANodeWithoutAPlaceForIt_WakesAnotherNode() {
        var web = await HostAsync(configure: static services => {
            TestJobs.AddTiers(services);
            services.Configure<JobsOptions>(static o => o.Queues[TierJob.Premium] = new JobQueueOptions { PerNode = 0 });
        });
        await web.StartWorkerAsync();
        var other = await RunningPeerAsync(web, static services => {
            TestJobs.AddTiers(services);
            SlowPolling(services);
        });
        await ListeningAsync(other);
        await using var wire = await WireAsync(web);

        var job = await web.EnqueueAsync(new TierJob(Tag()), new JobOptions { Queue = TierJob.Premium });
        await other.WaitForStateAsync(job.Id, JobState.Succeeded, Soon);

        Sent(web).Should().Be(1);
        other.Worker.HintsTaken.Should().BeGreaterThanOrEqualTo(1);
        (await wire.NextAsync()).Should().Be((JobHints.Channel, "/" + TierJob.Premium));
    }

    [Fact]
    public async Task Spec0073_FR011_AHintThatIsLost_BecauseTheListenerIsCutOff_CostsAPollingInterval() {
        var web = await HostAsync();
        // A worker that polls every second and, once cut off, stays deaf for a minute.
        var worker = await RunningPeerAsync(web, static services => {
            services.Configure<JobsOptions>(o => o.PollingInterval = TimeSpan.FromSeconds(1));
            services.AddSingleton(new PostgreSqlHintTimings { InitialReconnectDelay = TimeSpan.FromMinutes(1) });
        });
        await ListeningAsync(worker);
        await CutOffAsync(worker);

        var job = await web.EnqueueAsync(new PlainJob(Tag()));
        await worker.WaitForStateAsync(job.Id, JobState.Succeeded, Soon);

        Sent(web).Should().Be(1);
        worker.Worker.HintsTaken.Should().Be(0);
        worker.Worker.Listenings.Should().Be(1);
        worker.Logs.Has(Microsoft.Extensions.Logging.LogLevel.Warning, "listens for hints failed").Should().BeTrue();
    }

    [Fact]
    public async Task Spec0073_FR011_AfterTheListenerConnectedAgain_TheWorkerLooksIntoEveryStoreOnce() {
        var quiet = await HostAsync(configure: static services =>
            services.Configure<JobsOptions>(o => o.WakeOtherNodes = false));
        var worker = await RunningPeerAsync(quiet, static services => {
            SlowPolling(services);
            services.AddSingleton(new PostgreSqlHintTimings { InitialReconnectDelay = TimeSpan.FromMilliseconds(100) });
        });
        await ListeningAsync(worker);
        // A job whose hint never came: nothing wakes the worker before its next poll, a minute away.
        var job = await quiet.EnqueueAsync(new PlainJob(Tag()));

        await CutOffAsync(worker);
        await worker.WaitForStateAsync(job.Id, JobState.Succeeded, Soon);

        worker.Worker.Listenings.Should().Be(2);
        worker.Worker.HintsTaken.Should().Be(0);
        Sent(quiet).Should().Be(0);
    }

    [Fact]
    public async Task Spec0073_FR011_AListenerCutOffAgainAndAgain_ReconnectsEachTimeAfterTheInitialDelay() {
        var web = await HostAsync();
        // A delay that kept doubling across breaks would wait 0.3, 0.6, 1.2, 2.4 and 4.8 seconds.
        var worker = await RunningPeerAsync(web, static services => services.AddSingleton(new PostgreSqlHintTimings {
            InitialReconnectDelay = TimeSpan.FromMilliseconds(300), MaxReconnectDelay = TimeSpan.FromMinutes(1)
        }));
        await ListeningAsync(worker);
        var hints = Hints(worker);

        for (var cut = 1; cut <= 5; cut++) {
            var established = hints.Establishments;
            var started = Stopwatch.GetTimestamp();
            await CutOffAsync(worker);
            await Wait.UntilAsync(() => hints.Establishments > established, Soon);

            // The initial delay and a connect; the fifth unreset delay alone would be longer.
            Stopwatch.GetElapsedTime(started).Should().BeLessThan(TimeSpan.FromSeconds(3.5),
                $"a connection that listened starts the delay again, also before reconnect {cut}");
        }

        worker.Worker.Listenings.Should().Be(6);
    }

    [Fact]
    public async Task Spec0073_FR012_TurnedOff_ANodeSendsNoHint_AndAWorkerDoesNotListen() {
        var web = await HostAsync(configure: static services =>
            services.Configure<JobsOptions>(o => o.WakeOtherNodes = false));
        var deaf = await RunningPeerAsync(web, static services =>
            services.Configure<JobsOptions>(o => o.WakeOtherNodes = false));
        await Wait.UntilAsync(() => deaf.Worker.Polls >= 2);

        var job = await web.EnqueueAsync(new PlainJob(Tag()));
        await deaf.WaitForStateAsync(job.Id, JobState.Succeeded);

        Sent(web).Should().Be(0);
        Hints(web).Statements.Should().Be(0);
        deaf.Worker.Listenings.Should().Be(0);
        Hints(deaf).Establishments.Should().Be(0);
    }

    [Fact]
    public async Task Spec0073_FR012_AHostOnPostgreSql_HasTheHintsWithoutRegisteringThem() {
        var host = await HostAsync();

        host.Services.GetService<ISqlHints>().Should().BeOfType<PostgreSqlHints>();
        host.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<JobsOptions>>().Value.WakeOtherNodes
            .Should().BeTrue();
    }

    [Fact]
    public async Task Spec0073_FR013_UnderAStorePerTenant_TheHintGoesThroughTheCatalog_AndWakesTheTenantsStoreOnly() {
        var catalog = await ((PostgreSqlStoreFixture)Fixture).CreateDatabaseAsync(Ct);
        await using var web = TenantNode(catalog, static _ => { });
        await using var node = TenantNode(catalog, SlowPolling);
        await node.MigrateAsync(Ct);
        await node.Stores.ProvisionAsync("acme", cancellationToken: Ct);
        await node.Stores.ProvisionAsync("globex", cancellationToken: Ct);
        var worker = node.Services.GetRequiredService<JobWorker>();
        await worker.StartAsync(Ct);
        try {
            await Wait.UntilAsync(() => worker.Listenings >= 1 && worker.PollsByStore.Count == 2);
            await SettleAsync();
            var before = worker.PollsByStore;
            var tag = Tag();
            IReadOnlyDictionary<string, int>? atStart = null;
            Script.On(tag, call => {
                atStart = worker.PollsByStore;
                return Task.FromResult(Result.Success());
            });

            await using (var scope = web.Enter("acme")) {
                await scope.ServiceProvider.GetRequiredService<IJobs>().EnqueueAsync(new PlainJob(tag), Ct);
            }

            await Wait.UntilAsync(() => atStart is not null, Soon);

            web.Services.GetRequiredService<JobHints>().Sent.Should().Be(1);
            atStart!["acme"].Should().BeGreaterThan(before["acme"]);
            atStart["globex"].Should().Be(before["globex"]);
            // One connection listens for the node, whatever its stores, and it is on the catalog.
            (await ListeningConnectionsAsync(catalog)).Should().Be(1);
        }
        finally {
            Script.ReleaseAll();
            await worker.StopAsync(CancellationToken.None);
        }
    }

    // A node on a store per tenant: the catalog's database, the test jobs and their script.
    private TenantHost TenantNode(string catalog, Action<IServiceCollection> configure) {
        return TenantHost.Create(services => {
            services.AddElarionPostgreSqlTenantStores(catalog);
            services.AddLogging();
            JobStoreRegistration.Add(services, StoreHost.Sql, Script);
            configure(services);
        });
    }

    private static void SlowPolling(IServiceCollection services) {
        services.Configure<JobsOptions>(o => o.PollingInterval = Minute);
    }

    private static long Sent(JobTestHost host) {
        return host.Services.GetRequiredService<JobHints>().Sent;
    }

    private static PostgreSqlHints Hints(JobTestHost host) {
        return (PostgreSqlHints)host.Services.GetRequiredService<ISqlHints>();
    }

    // The worker listens, and the poll its listening made has passed, so what wakes it next is a hint.
    private static async Task ListeningAsync(JobTestHost host) {
        await Wait.UntilAsync(() => host.Worker.Listenings >= 1 && host.Worker.Polls >= 2);
        await SettleAsync();
    }

    // The poll that a start or a listening asked for counts itself before it reads; a moment more lets it read.
    private static Task SettleAsync() {
        return Task.Delay(TimeSpan.FromMilliseconds(200), Ct);
    }

    // Ends the server process of the node's listening connection, as a failover or a network cut does.
    private static async Task CutOffAsync(JobTestHost host) {
        var hints = Hints(host);
        var processId = hints.ListenerProcessId;
        processId.Should().NotBe(0);
        await host.ValueAsync<bool>($"SELECT pg_terminate_backend({processId})");
        await Wait.UntilAsync(() => hints.ListenerProcessId != processId);
    }

    private static async Task<EnqueuedJob> EnqueueInUnitAsync<TCommand>(JobTestHost host, TCommand command,
        JobOptions? options = null) where TCommand : class, ITestJob {
        await using var scope = host.CreateScope();
        await using var unit = await scope.UnitOfWork.BeginAsync(new UnitOfWorkOptions(), Ct);
        var enqueued = await scope.Get<IJobs>().EnqueueAsync(command, options ?? new JobOptions(), Ct);
        await unit.CommitAsync(Ct);
        return enqueued;
    }

    private static async Task<long> ListeningConnectionsAsync(string connectionString) {
        await using var session = await UnpooledNpgsqlSession.OpenAsync(connectionString, Ct);
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND query LIKE 'LISTEN %'",
            session.Connection);
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }

    // A listener of the test's own on the job hints' channel, to see what a node sends.
    private static async Task<Wire> WireAsync(JobTestHost host) {
        var session = await UnpooledNpgsqlSession.OpenAsync(((StoreTestHost)host.Inner).ConnectionString, Ct);
        await using (var listen = new NpgsqlCommand($"LISTEN {JobHints.Channel}", session.Connection))
            await listen.ExecuteNonQueryAsync(Ct);
        return new Wire(session);
    }

    private sealed class Wire : IAsyncDisposable {
        private readonly UnpooledNpgsqlSession _session;
        private readonly Queue<(string Channel, string Payload)> _received = new();

        public Wire(UnpooledNpgsqlSession session) {
            _session = session;
            _session.Connection.Notification += (_, args) => _received.Enqueue((args.Channel, args.Payload));
        }

        public async Task<(string Channel, string Payload)> NextAsync() {
            var deadline = Stopwatch.StartNew();
            while (_received.Count == 0 && deadline.Elapsed < Soon)
                await _session.Connection.WaitAsync(TimeSpan.FromMilliseconds(200), Ct);
            return _received.Count == 0 ? default : _received.Dequeue();
        }

        public ValueTask DisposeAsync() {
            return _session.DisposeAsync();
        }
    }
}

/// <summary>
/// SQLite carries no hints (spec 0073, FR-014): the workers keep polling, and an enqueue that its own node cannot start is
/// found by another node's poll.
/// </summary>
public sealed class SqliteJobWakeUpTests(SqliteJobStoreFixture fixture)
    : JobStoreTestBase(fixture), IClassFixture<SqliteJobStoreFixture> {
    [Fact]
    public async Task Spec0073_FR014_OnSqlite_ThereAreNoHints_AndAWorkerFindsAnotherNodesJobByPolling() {
        var web = await HostAsync();
        var worker = await RunningPeerAsync(web);

        var job = await web.EnqueueAsync(new PlainJob(Tag()));
        await worker.WaitForStateAsync(job.Id, JobState.Succeeded);

        web.Services.GetService<ISqlHints>().Should().BeNull();
        web.Services.GetRequiredService<JobHints>().Sent.Should().Be(0);
        worker.Worker.Listenings.Should().Be(0);
    }
}
