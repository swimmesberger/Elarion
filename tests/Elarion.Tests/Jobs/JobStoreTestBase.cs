using System.Diagnostics;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Jobs;

/// <summary>
/// The base of the job-store suites (spec 0068): each test gets nodes of its own on a fresh database, disposed after
/// the test, so the suites stay isolated though their classes run in parallel.
/// </summary>
public abstract class JobStoreTestBase(IJobStoreFixture fixture) : IAsyncDisposable {
    private readonly List<JobTestHost> _hosts = [];
    private readonly SchedulingProbe _probe = new();

    static JobStoreTestBase() {
        // Microsoft.Data.Sqlite waits for a busy database by sleeping on the calling thread, so the SQLite suites block
        // dozens of pool threads at once. The pool adds threads slowly, and every timer of the process ran seconds late:
        // a PostgreSQL worker's renewal came after the short test lease, and the worker let go of its run (FR-035). Enough
        // threads from the start keep the suites' timing what the tests assume.
        ThreadPool.GetMinThreads(out var workers, out var completions);
        ThreadPool.SetMinThreads(Math.Max(workers, 128), completions);
    }

    protected IJobStoreFixture Fixture => fixture;

    protected bool IsPostgreSql => fixture.IsPostgreSql;

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected JobScript Script { get; } = new();

    /// <summary>A node on a fresh database.</summary>
    protected async Task<JobTestHost> HostAsync(StoreHost kind = StoreHost.Sql, Action<IServiceCollection>? configure = null) {
        var host = await fixture.CreateHostAsync(kind, Script, configure);
        _hosts.Add(host);
        return host;
    }

    /// <summary>Another node on <paramref name="host"/>'s database.</summary>
    protected JobTestHost Peer(JobTestHost host, Action<IServiceCollection>? configure = null) {
        var peer = fixture.CreatePeer(host, configure);
        _hosts.Add(peer);
        return peer;
    }

    /// <summary>A node on a fresh database, its worker started.</summary>
    protected async Task<JobTestHost> RunningHostAsync(StoreHost kind = StoreHost.Sql, Action<IServiceCollection>? configure = null) {
        var host = await HostAsync(kind, configure);
        await host.StartWorkerAsync();
        return host;
    }

    /// <summary>Another node on <paramref name="host"/>'s database, its worker started.</summary>
    protected async Task<JobTestHost> RunningPeerAsync(JobTestHost host, Action<IServiceCollection>? configure = null) {
        var peer = Peer(host, configure);
        await peer.StartWorkerAsync();
        return peer;
    }

    /// <summary>A node on a fresh database that several tenants share: each enqueue enters its tenant itself.</summary>
    protected Task<JobTestHost> TenantHostAsync() {
        return HostAsync(configure: static services => {
            services.AddSingleton<ITenantResolver, NoTenantResolver>();
            services.AddElarionTenantScoping();
        });
    }

    /// <summary>Enqueues <paramref name="command"/> inside <paramref name="tenant"/>.</summary>
    protected static async Task<EnqueuedJob> EnqueueInAsync<TCommand>(JobTestHost host, string tenant, TCommand command,
        JobOptions? options = null) where TCommand : class, ITestJob {
        await using var scope = host.CreateScope();
        using var entered = scope.Get<ITenantContext>().Scope(tenant);
        return await scope.Get<IJobs>().EnqueueAsync(command, options ?? new JobOptions(), Ct);
    }

    /// <summary>Asks for the job <paramref name="id"/> to run again, inside <paramref name="tenant"/>.</summary>
    protected static async Task<JobRetryOutcome> RetryInAsync(JobTestHost host, string tenant, Guid id) {
        await using var scope = host.CreateScope();
        using var entered = scope.Get<ITenantContext>().Scope(tenant);
        return await scope.Get<IJobs>().RetryAsync(id, Ct);
    }

    /// <summary>The caller of <see cref="CallAsAsync{T}"/> that enters the system scope.</summary>
    protected const string SystemCaller = "system";

    /// <summary>
    /// Calls <see cref="IJobs"/> as <paramref name="caller"/>: inside that tenant, in no tenant when it is empty, or in the
    /// system scope for <see cref="SystemCaller"/>.
    /// </summary>
    protected static async Task<T> CallAsAsync<T>(JobTestHost host, string caller, Func<IJobs, Task<T>> call) {
        await using var scope = host.CreateScope();
        var tenant = scope.Get<ITenantContext>();
        using var entered = caller switch {
            "" => null,
            SystemCaller => tenant.SystemScope(),
            _ => tenant.Scope(caller)
        };
        return await call(scope.Get<IJobs>());
    }

    /// <summary>
    /// Whether <paramref name="caller"/> of <see cref="CallAsAsync{T}"/> sees a job enqueued inside
    /// <paramref name="owner"/> (FR-051): in a tenant only that tenant's; in no tenant and in the system scope every one.
    /// </summary>
    protected static bool Sees(string? owner, string caller) {
        return caller is "" or SystemCaller || owner == caller;
    }

    /// <summary>A job enqueued inside <paramref name="owner"/>, or in no tenant when it is <see langword="null"/>.</summary>
    protected static Task<EnqueuedJob> EnqueueOfAsync(JobTestHost host, string? owner, PlainJob command) {
        return owner is null ? host.EnqueueAsync(command) : EnqueueInAsync(host, owner, command);
    }

    /// <summary>What a call must not change of a job's row: what it answers, its cancel request and its counts.</summary>
    protected static async Task<(JobInfo Info, bool CancelRequested, int Failures, int Losses)> RowOfAsync(
        JobTestHost host, Guid id) {
        return (await host.GetAsync(id),
            await host.ValueAsync<bool>($"SELECT cancel_requested FROM elarion_jobs WHERE id = {id}"),
            await FailuresAsync(host, id), await LossesAsync(host, id));
    }

    protected static string Tag() {
        return "t" + Guid.NewGuid().ToString("N");
    }

    /// <summary>A worker row whose lease expired an hour ago, as a dead process leaves it.</summary>
    protected async Task<Guid> DeadWorkerAsync(JobTestHost host, bool suspected = false) {
        var id = Guid.CreateVersion7();
        DateTimeOffset? suspectedOn = suspected ? DateTimeOffset.UtcNow.AddHours(-1) : null;
        await host.ExecuteAsync(
            $"""
             INSERT INTO elarion_job_workers (id, node, started_on_utc, lease_until, suspected_on)
             VALUES ({id}, {"dead"}, {DateTimeOffset.UtcNow.AddHours(-2)}, {DateTimeOffset.UtcNow.AddHours(-1)}, {suspectedOn})
             """);
        return id;
    }

    /// <summary>Puts a waiting job into the state a worker leaves it in after it claimed it.</summary>
    protected static async Task ClaimAsAsync(JobTestHost host, Guid jobId, Guid workerId, int attempt = 1) {
        var claimed = await host.ExecuteAsync(
            $"""
             UPDATE elarion_jobs SET state = {"running"}, worker_id = {workerId}, attempt = {attempt},
                    started_on_utc = {DateTimeOffset.UtcNow}
             WHERE id = {jobId}
             """);
        Assert.Equal(1, claimed);
    }

    /// <summary>
    /// A job of a <c>WhenWaiting</c> rule stored under <paramref name="name"/> with <paramref name="key"/>, as a node that
    /// knew the job by that name left it.
    /// </summary>
    protected static async Task<Guid> StoreUnderAsync(JobTestHost host, string name, string key, string command,
        DateTimeOffset due, string state = "waiting") {
        var id = Guid.CreateVersion7();
        await host.ExecuteAsync(
            $"""
             INSERT INTO elarion_jobs (id, name, job_key, queue, command, state, single_waiting, due_on_utc, attempt,
                                       failures, losses, cancel_requested, enqueued_on_utc)
             VALUES ({id}, {name}, {key}, {"default"}, {command}, {state}, {true}, {due}, 0, 0, 0, {false},
                     {DateTimeOffset.UtcNow})
             """);
        return id;
    }

    /// <summary>The stored command of a renamed job of <paramref name="rule"/>; a merge job's one item is its tag.</summary>
    protected static string RenamedCommand(string rule, string tag, string key) {
        return rule switch {
            "keep" => System.Text.Json.JsonSerializer.Serialize(new RenamedKeepJob(tag, key),
                TestJobsJsonContext.Default.RenamedKeepJob),
            "replace" => System.Text.Json.JsonSerializer.Serialize(new RenamedReplaceJob(tag, key),
                TestJobsJsonContext.Default.RenamedReplaceJob),
            _ => System.Text.Json.JsonSerializer.Serialize(new RenamedMergeJob(tag, key, [tag]),
                TestJobsJsonContext.Default.RenamedMergeJob)
        };
    }

    /// <summary>Enqueues the renamed job of <paramref name="rule"/>; a merge job's one item is its tag.</summary>
    protected static Task<EnqueuedJob> EnqueueRenamedAsync(JobTestHost host, string rule, string tag, string key,
        JobOptions? options = null) {
        return rule switch {
            "keep" => host.EnqueueAsync(new RenamedKeepJob(tag, key), options),
            "replace" => host.EnqueueAsync(new RenamedReplaceJob(tag, key), options),
            _ => host.EnqueueAsync(new RenamedMergeJob(tag, key, [tag]), options)
        };
    }

    /// <summary>
    /// One claim of a worker of its own on <paramref name="host"/>'s store, outside the hosted loop: with room for every
    /// due job of the default queue, and the schedule step for <paramref name="schedules"/>. Fails when it does not return
    /// within twenty seconds.
    /// </summary>
    internal static async Task<Elarion.Jobs.ClaimResult> ClaimOnceAsync(JobTestHost host,
        Elarion.Jobs.ScheduleClaim? schedules = null) {
        Elarion.Jobs.JobStoreWorker store;
        await using (var scope = host.CreateScope()) {
            var provider = await Elarion.Jobs.JobStatements.ProviderOfAsync(scope.Get<ISqlSession>(), Ct);
            store = new Elarion.Jobs.JobStoreWorker("", scope.Get<IServiceScopeFactory>(), provider);
        }

        await store.RegisterAsync(TestTimings.Short, Ct);
        var catalog = host.Services.GetRequiredService<Elarion.Jobs.JobCatalog>();
        string[] known = [.. catalog.All.SelectMany(static job => job.Aliases.Prepend(job.Name))];
        var json = host.Services.GetRequiredService<Elarion.Abstractions.Serialization.IElarionJsonSerialization>().Options;
        return await store.ClaimAsync(known, [], catalog, static () => new Elarion.Jobs.NodeRoom([new Elarion.Jobs.QueueRoom("default", 100)], 100),
                static _ => null,
                host.Services.GetRequiredService<TimeProvider>(), Random.Shared.NextDouble, json, TestTimings.Short,
                schedules, Ct)
            .WaitAsync(TimeSpan.FromSeconds(20), Ct);
    }

    /// <summary>What names a test's database in a connection: its file on SQLite, its database on PostgreSQL.</summary>
    protected static string DatabaseOf(System.Data.Common.DbConnection connection) {
        return connection.DataSource + "/" + connection.Database;
    }

    protected static Task<int> LossesAsync(JobTestHost host, Guid jobId) {
        return host.ValueAsync<int>($"SELECT losses FROM elarion_jobs WHERE id = {jobId}");
    }

    protected static Task<int> FailuresAsync(JobTestHost host, Guid jobId) {
        return host.ValueAsync<int>($"SELECT failures FROM elarion_jobs WHERE id = {jobId}");
    }

    /// <summary>
    /// What a failed timing assertion needs to be explained: how late the thread pool ran a short delay at worst during
    /// the test, and the warnings of every node.
    /// </summary>
    protected string Diagnostics() {
        var warnings = _hosts.SelectMany(static (host, index) => host.Logs.Entries
            .Where(static entry => entry.Level >= Microsoft.Extensions.Logging.LogLevel.Warning)
            .Select(entry => $"node {index}: {entry.Message}"));
        return $"the thread pool ran a 20 ms delay up to {_probe.MaxLateness.TotalMilliseconds:0} ms late; warnings: "
               + string.Join(" | ", warnings);
    }

    public async ValueTask DisposeAsync() {
        _probe.Dispose();
        Script.ReleaseAll();
        for (var index = _hosts.Count - 1; index >= 0; index--) await _hosts[index].DisposeAsync();
        GC.SuppressFinalize(this);
    }
}

/// <summary>Measures how late the thread pool runs a short delay, the cause of a renewal that comes too late.</summary>
internal sealed class SchedulingProbe : IDisposable {
    private readonly CancellationTokenSource _stop = new();
    private long _maxLateTicks;

    public SchedulingProbe() {
        _ = RunAsync(_stop.Token);
    }

    public TimeSpan MaxLateness => TimeSpan.FromTicks(Interlocked.Read(ref _maxLateTicks));

    private async Task RunAsync(CancellationToken ct) {
        var period = TimeSpan.FromMilliseconds(20);
        while (!ct.IsCancellationRequested) {
            var started = Stopwatch.GetTimestamp();
            try {
                await Task.Delay(period, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) {
                return;
            }

            var late = (Stopwatch.GetElapsedTime(started) - period).Ticks;
            long seen;
            while (late > (seen = Interlocked.Read(ref _maxLateTicks))
                   && Interlocked.CompareExchange(ref _maxLateTicks, late, seen) != seen) {
            }
        }
    }

    public void Dispose() {
        _stop.Cancel();
        _stop.Dispose();
    }
}
