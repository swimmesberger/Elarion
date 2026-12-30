using System.Collections.Concurrent;
using System.Data;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Resilience;
using Elarion.Abstractions.Stores;
using Elarion.Jobs;
using Microsoft.Extensions.Hosting;
using Elarion.Workflows;
using Elarion.Queues;
using Elarion.Pipeline;
using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Elarion.Tests.Jobs;

/// <summary>
/// The database the job-store suites run against (spec 0068, FR-045): one fixture per database hands out hosts whose
/// job tables were created by the store's migration stream, each a node of its own on one database.
/// </summary>
public interface IJobStoreFixture {
    /// <summary>Whether the database is PostgreSQL rather than SQLite.</summary>
    bool IsPostgreSql { get; }

    /// <summary>A node on a fresh database, with the test jobs, the script and short lease timings.</summary>
    Task<JobTestHost> CreateHostAsync(StoreHost kind, JobScript script, Action<IServiceCollection>? configure = null);

    /// <summary>Another node of <paramref name="host"/>'s deployment, on the same database.</summary>
    JobTestHost CreatePeer(JobTestHost host, Action<IServiceCollection>? configure = null);
}

/// <summary>The registrations every job-store host gets: the store, the test jobs, short timings.</summary>
internal static class JobStoreRegistration {
    public const string QuickRetry = "jobs-test-quick";
    public const string ShortTimeout = "jobs-test-timeout";

    public const string SlowRetry = "jobs-test-slow";

    /// <summary>The store, the test jobs and short timings; <paramref name="runWorker"/> off for the test support's drain.</summary>
    public static void Add(IServiceCollection services, StoreHost kind, JobScript script, bool runWorker = true) {
        services.AddSingleton(script);
        services.AddSingleton(new JobHostKind(kind));
        services.AddSingleton(new ResiliencePolicyMetadataRegistration {
            Metadata = new ResiliencePolicyMetadata {
                Name = QuickRetry,
                Retry = new ResilienceRetryOptions {
                    MaxRetryAttempts = 2, Delay = TimeSpan.FromMilliseconds(10), Backoff = ResilienceBackoffType.Constant
                }
            }
        });
        services.AddSingleton(new ResiliencePolicyMetadataRegistration {
            Metadata = new ResiliencePolicyMetadata { Name = ShortTimeout, Timeout = TimeSpan.FromMilliseconds(300) }
        });
        services.AddSingleton(new ResiliencePolicyMetadataRegistration {
            Metadata = new ResiliencePolicyMetadata {
                Name = SlowRetry,
                Retry = new ResilienceRetryOptions {
                    MaxRetryAttempts = 1, Delay = TimeSpan.FromSeconds(10), Backoff = ResilienceBackoffType.Constant
                }
            }
        });
        var logs = new JobLogs();
        services.AddSingleton(logs);
        services.AddSingleton<ILoggerProvider>(logs);
        services.AddElarionQueues(configure: options => {
            options.PollingInterval = TimeSpan.FromMilliseconds(50);
            options.LeaseDuration = TimeSpan.FromSeconds(2);
            options.ShutdownGrace = TimeSpan.FromSeconds(5);
            options.RunWorker = runWorker;
        });
        services.AddElarionJobs();
        TestJobs.AddAll(services);
        // The states the test jobs save (spec 0082), as an application contributes its context.
        services.ConfigureElarionJson(static options => options.TypeInfoResolvers.Add(JobStateJsonContext.Default));
    }
}

/// <summary>The kind of host, for the handlers that write a business row the way the host does.</summary>
public sealed record JobHostKind(StoreHost Kind);

/// <summary>The job store on PostgreSQL. Skips when Docker is unavailable.</summary>
public sealed class PostgreSqlJobStoreFixture : PostgreSqlStoreFixture, IJobStoreFixture {
    public bool IsPostgreSql => true;

    public async Task<JobTestHost> CreateHostAsync(StoreHost kind, JobScript script, Action<IServiceCollection>? configure = null) {
        var host = await CreateHostAsync(kind, services => {
            JobStoreRegistration.Add(services, kind, script);
            configure?.Invoke(services);
        });
        return new JobTestHost(this, host, script);
    }

    public JobTestHost CreatePeer(JobTestHost host, Action<IServiceCollection>? configure = null) {
        var peer = CreatePeer((StoreTestHost)host.Inner, services => {
            JobStoreRegistration.Add(services, host.Kind, host.Script);
            configure?.Invoke(services);
        });
        return new JobTestHost(this, peer, host.Script);
    }

    protected override void AddStore(IServiceCollection services) {
        // The jobs are registered per host, with the test's script.
    }
}

/// <summary>The job store on SQLite, in process: always runs.</summary>
public sealed class SqliteJobStoreFixture : SqliteStoreFixture, IJobStoreFixture {
    public bool IsPostgreSql => false;

    public async Task<JobTestHost> CreateHostAsync(StoreHost kind, JobScript script, Action<IServiceCollection>? configure = null) {
        var host = await CreateHostAsync(kind, services => {
            JobStoreRegistration.Add(services, kind, script);
            configure?.Invoke(services);
        });
        return new JobTestHost(this, host, script);
    }

    public JobTestHost CreatePeer(JobTestHost host, Action<IServiceCollection>? configure = null) {
        var peer = CreatePeer((SqliteStoreTestHost)host.Inner, services => {
            JobStoreRegistration.Add(services, host.Kind, host.Script);
            configure?.Invoke(services);
        });
        return new JobTestHost(this, peer, host.Script);
    }

    protected override void AddStore(IServiceCollection services) {
        // The jobs are registered per host, with the test's script.
    }
}

/// <summary>
/// One node of a job-store test: its services, its worker (started on request), and the reads a test asserts with.
/// Disposing it stops the worker gracefully unless it crashed.
/// </summary>
public sealed class JobTestHost : IAsyncDisposable {
    private readonly IAsyncDisposable _inner;
    private readonly StoreHostView _view;
    private bool _started;
    private bool _crashed;
    private bool _stopped;

    internal JobTestHost(IJobStoreFixture fixture, StoreTestHost host, JobScript script) {
        Fixture = fixture;
        Inner = host;
        _inner = host;
        _view = StoreHostView.Of(host);
        Script = script;
    }

    internal JobTestHost(IJobStoreFixture fixture, SqliteStoreTestHost host, JobScript script) {
        Fixture = fixture;
        Inner = host;
        _inner = host;
        _view = StoreHostView.Of(host);
        Script = script;
    }

    public IJobStoreFixture Fixture { get; }

    public object Inner { get; }

    public JobScript Script { get; }

    public StoreHost Kind => _view.Kind;

    public IServiceProvider Services => _view.Services;

    internal QueueWorker Worker => Services.GetRequiredService<QueueWorker>();

    internal JobUpkeep Upkeep => Services.GetRequiredService<JobUpkeep>();

    public JobLogs Logs => Services.GetRequiredService<JobLogs>();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public StoreTestScope CreateScope() {
        return _view.CreateScope();
    }

    public Task<long> CountBusinessRowsAsync(string tag) {
        return _view.CountBusinessRowsAsync(tag);
    }

    /// <summary>Starts this node's workers: of its jobs and, where the test composed them, of its queues and workflows.</summary>
    public async Task StartWorkerAsync() {
        _started = true;
        foreach (var worker in Workers()) await worker.StartAsync(Ct);
    }

    /// <summary>Stops this node's workers as a shutdown does.</summary>
    public async Task StopWorkerAsync() {
        _stopped = true;
        foreach (var worker in Workers()) await worker.StopAsync(CancellationToken.None);
    }

    private List<IHostedService> Workers() {
        IHostedService?[] workers = [Worker, Upkeep, Services.GetService<WorkflowUpkeep>()];
        return [.. workers.OfType<IHostedService>()];
    }

    /// <summary>Kills this node's workers: no renewal, no claim, no write any more; its handlers may still finish.</summary>
    public void Crash() {
        _crashed = true;
        Worker.Crash();
    }

    /// <summary>Enqueues on a scope of its own, outside a unit of work.</summary>
    public async Task<EnqueuedJob> EnqueueAsync<TCommand>(TCommand command, JobOptions? options = null)
        where TCommand : class, ICommand {
        await using var scope = CreateScope();
        return await scope.Get<IJobs>().EnqueueAsync(command, options ?? new JobOptions(), Ct);
    }

    public async Task<JobInfo> GetAsync(Guid id) {
        await using var scope = CreateScope();
        return (await scope.Get<IJobs>().GetAsync(id, Ct))!;
    }

    /// <summary>Polls the job until <paramref name="until"/> holds; fails after <paramref name="timeout"/>.</summary>
    public async Task<JobInfo> WaitForAsync(Guid id, Func<JobInfo, bool> until, TimeSpan? timeout = null) {
        JobInfo? last = null;
        await Wait.UntilAsync(async () => until(last = await GetAsync(id)), timeout,
            () => $"job {id} is {last?.State} after {last?.Attempts} attempt(s), error {last?.LastError?.Code}");
        return last!;
    }

    public Task<JobInfo> WaitForStateAsync(Guid id, JobState state, TimeSpan? timeout = null) {
        return WaitForAsync(id, job => job.State == state, timeout);
    }

    public Task<T> ValueAsync<T>(SqlInterpolatedStringHandler sql) {
        return ValueAsync<T>(new SqlStatement(sql));
    }

    public Task<int> ExecuteAsync(SqlInterpolatedStringHandler sql) {
        return ExecuteAsync(new SqlStatement(sql));
    }

    public async Task<T> ValueAsync<T>(SqlStatement statement) {
        await using var scope = CreateScope();
        return (await scope.Session.QueryValueAsync<T>(statement, Ct))!;
    }

    public async Task<int> ExecuteAsync(SqlStatement statement) {
        await using var scope = CreateScope();
        return await scope.Session.ExecuteAsync(statement, Ct);
    }

    public async ValueTask DisposeAsync() {
        Script.ReleaseAll();
        if (_started && !_crashed && !_stopped) {
            try {
                foreach (var worker in Workers())
                    await worker.StopAsync(new CancellationTokenSource(TimeSpan.FromSeconds(20)).Token);
            }
            catch (OperationCanceledException) {
                // A test that left a handler hanging.
            }
        }

        await _inner.DisposeAsync();
    }
}

/// <summary>Polling without fixed sleeps in assertions: a condition is waited for, up to a generous timeout.</summary>
public static class Wait {
    public static readonly TimeSpan Default = TimeSpan.FromSeconds(30);

    public static async Task UntilAsync(Func<Task<bool>> condition, TimeSpan? timeout = null, Func<string>? describe = null) {
        var deadline = DateTime.UtcNow + (timeout ?? Default);
        while (true) {
            if (await condition()) return;

            if (DateTime.UtcNow > deadline)
                Assert.Fail($"Timed out waiting: {describe?.Invoke() ?? "condition"}");

            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }

    public static Task UntilAsync(Func<bool> condition, TimeSpan? timeout = null, Func<string>? describe = null) {
        return UntilAsync(() => Task.FromResult(condition()), timeout, describe);
    }
}

/// <summary>One call of a test job's handler.</summary>
public sealed class JobCall(ITestJob command, IServiceProvider services, StoreHost kind, IJobContext context, CancellationToken ct) {
    public ITestJob Command { get; } = command;

    public IServiceProvider Services { get; } = services;

    public Guid? JobId { get; } = context.JobId;

    public int Attempt { get; } = context.Attempt;

    /// <summary>The time the schedule's run was planned for (spec 0069, FR-016).</summary>
    public DateTimeOffset? PlannedFor { get; } = context.PlannedFor;

    public bool IsJob { get; } = context.IsJob;

    /// <summary>The scope's job context, for the progress and the state of the run (spec 0082).</summary>
    public IJobContext Context { get; } = context;

    public CancellationToken Token { get; } = ct;

    public System.Diagnostics.Activity? Activity { get; } = System.Diagnostics.Activity.Current;

    /// <summary>The tenant the handler runs inside, on a host whose tenants share one database.</summary>
    public string? TenantId { get; } = (services.GetService(typeof(ITenantContext)) as ITenantContext)?.TenantId;

    /// <summary>Writes a business row in the handler's unit of work, the way the host does.</summary>
    public async Task WriteRowAsync(string? tag = null) {
        await using var scope = new ScopeView(Services);
        await new StoreTestScope(kind, scope.Scope).WriteBusinessRowAsync(tag ?? Command.Tag, Token);
    }

    // StoreTestScope wants a scope; the handler's own scope is passed without being disposed.
    private sealed class ScopeView(IServiceProvider services) : IAsyncDisposable {
        public AsyncServiceScope Scope { get; } = new(new Borrowed(services));

        public ValueTask DisposeAsync() {
            return ValueTask.CompletedTask;
        }

        private sealed class Borrowed(IServiceProvider services) : IServiceScope {
            public IServiceProvider ServiceProvider => services;

            public void Dispose() {
                // Borrowed: the worker disposes the scope.
            }
        }
    }
}

/// <summary>
/// What the test jobs' handlers do, by tag: by default they write a business row and succeed. Every call is recorded;
/// gates let a test hold a handler until it releases it.
/// </summary>
public sealed class JobScript {
    private readonly ConcurrentDictionary<string, Func<JobCall, Task<Result>>> _byTag = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _gates = new(StringComparer.Ordinal);

    public ConcurrentQueue<JobCall> Calls { get; } = new();

    /// <summary>What a handler does for a tag with no behavior of its own; by default it writes a row and succeeds.</summary>
    public Func<JobCall, Task<Result>>? Default { get; set; }

    public void On(string tag, Func<JobCall, Task<Result>> behavior) {
        _byTag[tag] = behavior;
    }

    public IReadOnlyList<JobCall> CallsOf(string tag) {
        return Calls.Where(call => call.Command.Tag == tag).ToList();
    }

    /// <summary>A gate the handler of <paramref name="name"/> waits at; released by <see cref="Release"/> or the test's end.</summary>
    public Task GateAsync(string name, CancellationToken ct) {
        return _gates.GetOrAdd(name, static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
            .Task.WaitAsync(ct);
    }

    public void Release(string name) {
        _gates.GetOrAdd(name, static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
            .TrySetResult();
    }

    public void ReleaseAll() {
        foreach (var gate in _gates.Values) gate.TrySetResult();
    }

    internal async Task<Result> RunAsync(JobCall call) {
        Calls.Enqueue(call);
        if (_byTag.TryGetValue(call.Command.Tag, out var behavior)) return await behavior(call);

        if (Default is { } fallback) return await fallback(call);

        await call.WriteRowAsync();
        return Result.Success();
    }
}

/// <summary>A test job's command.</summary>
public interface ITestJob : ICommand {
    string Tag { get; }
}

public sealed record PlainJob(string Tag) : ITestJob;

public sealed record ReadCommittedJob(string Tag) : ITestJob;

public sealed record RepeatableReadJob(string Tag) : ITestJob;

public sealed record SerializableJob(string Tag) : ITestJob;

public sealed record NoTransactionJob(string Tag) : ITestJob;

/// <summary>A <c>[NoTransaction]</c> job that retries quickly (spec 0082).</summary>
public sealed record NoTransactionRetryJob(string Tag) : ITestJob;

/// <summary>A transactional job whose transaction takes no write lock until its first write, on SQLite too.</summary>
public sealed record DeferredJob(string Tag) : ITestJob;

public sealed record KeyedJob(string Tag, string Key) : ITestJob;

/// <summary>A job whose key runs in order (spec 0104); a final failure holds the key up.</summary>
public sealed record OrderedJob(string Tag, string Key) : ITestJob;

/// <summary>As <see cref="OrderedJob"/>, but the key goes on after a final failure.</summary>
public sealed record OrderedPastFailuresJob(string Tag, string Key) : ITestJob;

/// <summary>A job of <see cref="OrderedJob"/>'s keys whose transaction reads one snapshot.</summary>
public sealed record OrderedSerializableJob(string Tag, string Key) : ITestJob;

public sealed record KeepJob(string Tag, string Key) : ITestJob;

public sealed record SingleJob(string Tag) : ITestJob;

public sealed record ReplaceJob(string Tag, string Key) : ITestJob;

public sealed record MergeJob(string Tag, string Key, string[] Items) : ITestJob, IMergeableJob<MergeJob> {
    /// <summary>The item that makes a merge throw, as an application's merge may for a pair it cannot combine.</summary>
    public const string Refused = "refused";

    public static MergeJob Merge(MergeJob waiting, MergeJob next) {
        if (waiting.Items.Contains(Refused) || next.Items.Contains(Refused))
            throw new InvalidOperationException("These two commands cannot be merged.");

        return next with { Items = [.. waiting.Items, .. next.Items] };
    }
}

public sealed record FailOnInterruptJob(string Tag) : ITestJob;

public sealed record QuickRetryJob(string Tag) : ITestJob;

public sealed record ReportJob(string Tag) : ITestJob;

public sealed record UnknownJob(string Tag) : ITestJob;

public sealed record TimeoutJob(string Tag) : ITestJob;

/// <summary>A job whose one retry waits ten seconds.</summary>
public sealed record SlowRetryJob(string Tag) : ITestJob;

/// <summary>A job a test registers under a name of its own, so the metrics it asserts on are the test's alone.</summary>
public sealed record TelemetryJob(string Tag) : ITestJob;

/// <summary>A <c>Keep</c> job that was renamed: its former name is an alias.</summary>
public sealed record RenamedKeepJob(string Tag, string Key) : ITestJob;

/// <summary>A <c>Replace</c> job that was renamed: its former name is an alias.</summary>
public sealed record RenamedReplaceJob(string Tag, string Key) : ITestJob;

/// <summary>A <c>Merge</c> job that was renamed: its former name is an alias.</summary>
public sealed record RenamedMergeJob(string Tag, string Key, string[] Items) : ITestJob;

/// <summary>A <c>Replace</c> job keyed by a <see cref="Guid"/>: the deadline of an order (spec 0073).</summary>
public sealed record DeadlineJob(string Tag, Guid OrderId) : ITestJob;

/// <summary>A <c>Keep</c> job keyed by an integral member (spec 0073).</summary>
public sealed record NumberedJob(string Tag, int Number) : ITestJob;

/// <summary>The command of a schedule's job (spec 0069): created without a value, as <c>ELJOB010</c> demands.</summary>
public sealed record ScheduledJob(string Tag) : ITestJob {
    public const string Scheduled = "scheduled";

    public ScheduledJob() : this(Scheduled) {
    }
}

/// <summary>The command of a second schedule's job, which takes over a former name of the first.</summary>
public sealed record OtherScheduledJob(string Tag) : ITestJob {
    public const string Other = "other-scheduled";

    public OtherScheduledJob() : this(Other) {
    }
}

/// <summary>The command of a third schedule's job, for the operations that list schedules (spec 0082).</summary>
public sealed record ThirdScheduledJob(string Tag) : ITestJob {
    public const string Third = "third-scheduled";

    public ThirdScheduledJob() : this(Third) {
    }
}

/// <summary>
/// A job of two tiers (spec 0084): it waits in <c>ocr</c> unless its enqueue names <c>ocr-premium</c>; registered by
/// <see cref="TestJobs.AddTiers"/> only, so the queue lists of the other suites stay as they are.
/// </summary>
public sealed record TierJob(string Tag) : ITestJob {
    public const string Queue = "ocr";
    public const string Premium = "ocr-premium";
}

/// <summary>A job of a third queue beside the tiers, of the same priority as one of them in the tests of the order.</summary>
public sealed record BatchJob(string Tag) : ITestJob {
    public const string Queue = "batch";
}

/// <summary>A job of the whole application (spec 0070): <c>[OwnStore]</c> on a <c>[NoTransaction]</c> handler.</summary>
public sealed record AcrossJob(string Tag) : ITestJob;

/// <summary>A job of the whole application with a key.</summary>
public sealed record AcrossKeyedJob(string Tag, string Key) : ITestJob;

/// <summary>A job of the whole application under <c>Keep</c>, with a key.</summary>
public sealed record AcrossKeepJob(string Tag, string Key) : ITestJob;

/// <summary>A job of the whole application under <c>Merge</c>, with a key.</summary>
public sealed record AcrossMergeJob(string Tag, string Key) : ITestJob;

/// <summary>A job of the whole application that retries quickly.</summary>
public sealed record AcrossRetryJob(string Tag) : ITestJob;

/// <summary>The command of a schedule's job of the whole application.</summary>
public sealed record AcrossScheduledJob(string Tag) : ITestJob {
    public const string Scheduled = "across-scheduled";

    public AcrossScheduledJob() : this(Scheduled) {
    }
}

[JsonSerializable(typeof(PlainJob))]
[JsonSerializable(typeof(ReadCommittedJob))]
[JsonSerializable(typeof(RepeatableReadJob))]
[JsonSerializable(typeof(SerializableJob))]
[JsonSerializable(typeof(NoTransactionJob))]
[JsonSerializable(typeof(NoTransactionRetryJob))]
[JsonSerializable(typeof(DeferredJob))]
[JsonSerializable(typeof(KeyedJob))]
[JsonSerializable(typeof(OrderedJob))]
[JsonSerializable(typeof(OrderedPastFailuresJob))]
[JsonSerializable(typeof(OrderedSerializableJob))]
[JsonSerializable(typeof(KeepJob))]
[JsonSerializable(typeof(SingleJob))]
[JsonSerializable(typeof(ReplaceJob))]
[JsonSerializable(typeof(MergeJob))]
[JsonSerializable(typeof(FailOnInterruptJob))]
[JsonSerializable(typeof(QuickRetryJob))]
[JsonSerializable(typeof(ReportJob))]
[JsonSerializable(typeof(UnknownJob))]
[JsonSerializable(typeof(TimeoutJob))]
[JsonSerializable(typeof(SlowRetryJob))]
[JsonSerializable(typeof(TelemetryJob))]
[JsonSerializable(typeof(RenamedKeepJob))]
[JsonSerializable(typeof(RenamedReplaceJob))]
[JsonSerializable(typeof(RenamedMergeJob))]
[JsonSerializable(typeof(DeadlineJob))]
[JsonSerializable(typeof(NumberedJob))]
[JsonSerializable(typeof(ScheduledJob))]
[JsonSerializable(typeof(OtherScheduledJob))]
[JsonSerializable(typeof(ThirdScheduledJob))]
[JsonSerializable(typeof(TierJob))]
[JsonSerializable(typeof(BatchJob))]
[JsonSerializable(typeof(AcrossJob))]
[JsonSerializable(typeof(AcrossKeyedJob))]
[JsonSerializable(typeof(AcrossKeepJob))]
[JsonSerializable(typeof(AcrossMergeJob))]
[JsonSerializable(typeof(AcrossRetryJob))]
[JsonSerializable(typeof(AcrossScheduledJob))]
internal sealed partial class TestJobsJsonContext : JsonSerializerContext;

/// <summary>The cursor a test job saves (spec 0082).</summary>
public sealed record JobCursor(int Page);

/// <summary>A state as large as a test makes it.</summary>
public sealed record LargeState(string Data);

/// <summary>A state no JSON context lists.</summary>
public sealed record UnlistedState(int Value);

[JsonSerializable(typeof(JobCursor))]
[JsonSerializable(typeof(LargeState))]
internal sealed partial class JobStateJsonContext : JsonSerializerContext;

/// <summary>
/// The test jobs, registered the way the generator registers a <c>[Job]</c> handler (ADR-0221): the descriptor as a
/// singleton, and the handler's pipeline with the completion stage directly inside the transaction stage.
/// </summary>
internal static class TestJobs {
    public static void AddAll(IServiceCollection services) {
        Add<PlainJob>(services, "test.plain", d => d with { Aliases = ["test.plain-former"] });
        Add<ReadCommittedJob>(services, "test.read-committed", isolation: IsolationLevel.ReadCommitted);
        Add<RepeatableReadJob>(services, "test.repeatable-read", isolation: IsolationLevel.RepeatableRead);
        Add<SerializableJob>(services, "test.serializable", isolation: IsolationLevel.Serializable);
        Add<NoTransactionJob>(services, "test.no-transaction", transactional: false);
        Add<NoTransactionRetryJob>(services, "test.no-transaction-retry",
            d => d with { RetryPolicy = JobStoreRegistration.QuickRetry }, transactional: false);
        Add<DeferredJob>(services, "test.deferred", isolation: IsolationLevel.ReadUncommitted);
        // The jobs the tests hold at a gate take SQLite's write lock only at their first write, so the test and the
        // other nodes can write while the handler waits (an immediate transaction would hold it from the start).
        const IsolationLevel deferred = IsolationLevel.ReadUncommitted;
        Add<KeyedJob>(services, "test.keyed", d => d with { Key = static c => "item:" + ((KeyedJob)c).Key }, isolation: deferred);
        Add<KeepJob>(services, "test.keep",
            d => d with {
                WhenWaiting = WhenWaiting.Keep, Key = static c => "keep:" + ((KeepJob)c).Key, KeyScope = "keep",
                KeyValueType = typeof(string)
            }, isolation: deferred);
        Add<SingleJob>(services, "test.single", d => d with { WhenWaiting = WhenWaiting.Keep }, isolation: deferred);
        Add<ReplaceJob>(services, "test.replace",
            d => d with {
                WhenWaiting = WhenWaiting.Replace, Key = static c => "replace:" + ((ReplaceJob)c).Key, KeyScope = "replace",
                KeyValueType = typeof(string)
            }, isolation: deferred);
        Add<MergeJob>(services, "test.merge", d => d with {
            WhenWaiting = WhenWaiting.Merge,
            Key = static c => "merge:" + ((MergeJob)c).Key,
            KeyScope = "merge",
            KeyValueType = typeof(string),
            Merge = static (waiting, next) => MergeJob.Merge((MergeJob)waiting, (MergeJob)next)
        }, isolation: deferred);
        Add<FailOnInterruptJob>(services, "test.fail-on-interrupt", d => d with { OnInterrupted = OnInterrupted.Fail });
        Add<QuickRetryJob>(services, "test.quick-retry", d => d with { RetryPolicy = JobStoreRegistration.QuickRetry });
        Add<ReportJob>(services, "test.report", d => d with { Queue = "reports" }, isolation: deferred);
        Add<TimeoutJob>(services, "test.timeout", d => d with { RetryPolicy = JobStoreRegistration.ShortTimeout },
            transactional: false);
        Add<SlowRetryJob>(services, "test.slow-retry", d => d with { RetryPolicy = JobStoreRegistration.SlowRetry });
        Add<RenamedKeepJob>(services, "test.renamed-keep", d => d with {
            Aliases = ["test.renamed-keep-former"], WhenWaiting = WhenWaiting.Keep,
            Key = static c => "renamed:" + ((RenamedKeepJob)c).Key,
            KeyScope = "renamed",
            KeyValueType = typeof(string)
        }, isolation: deferred);
        Add<RenamedReplaceJob>(services, "test.renamed-replace", d => d with {
            Aliases = ["test.renamed-replace-former"], WhenWaiting = WhenWaiting.Replace,
            Key = static c => "renamed:" + ((RenamedReplaceJob)c).Key,
            KeyScope = "renamed",
            KeyValueType = typeof(string)
        }, isolation: deferred);
        Add<RenamedMergeJob>(services, "test.renamed-merge", d => d with {
            Aliases = ["test.renamed-merge-former"], WhenWaiting = WhenWaiting.Merge,
            Key = static c => "renamed:" + ((RenamedMergeJob)c).Key,
            KeyScope = "renamed",
            KeyValueType = typeof(string),
            Merge = static (waiting, next) =>
                (RenamedMergeJob)next with { Items = [.. ((RenamedMergeJob)waiting).Items, .. ((RenamedMergeJob)next).Items] }
        }, isolation: deferred);
        // Spec 0073: jobs found and cancelled by a key of the other two types the calls take.
        Add<DeadlineJob>(services, "test.deadline", d => d with {
            WhenWaiting = WhenWaiting.Replace,
            Key = static c => "deadline:" + ExclusiveLocks.Key(((DeadlineJob)c).OrderId),
            KeyScope = "deadline",
            KeyValueType = typeof(Guid)
        }, isolation: deferred);
        Add<NumberedJob>(services, "test.numbered", d => d with {
            WhenWaiting = WhenWaiting.Keep,
            Key = static c => "numbered:" + ExclusiveLocks.Key(((NumberedJob)c).Number),
            KeyScope = "numbered",
            KeyValueType = typeof(long)
        }, isolation: deferred);
    }

    /// <summary>
    /// The jobs of the tiers (spec 0084): <see cref="TierJob"/>, which declares <c>ocr</c> and <c>ocr-premium</c>, and
    /// <see cref="BatchJob"/> in <c>batch</c>. Neither runs in a transaction, so a run held at a gate sends no statement,
    /// and both retry quickly.
    /// </summary>
    public static void AddTiers(IServiceCollection services) {
        Add<TierJob>(services, "test.tier", static d => d with {
            Queue = TierJob.Queue, OtherQueues = [TierJob.Premium], RetryPolicy = JobStoreRegistration.QuickRetry
        }, transactional: false);
        Add<BatchJob>(services, "test.batch", static d => d with {
            Queue = BatchJob.Queue, RetryPolicy = JobStoreRegistration.QuickRetry
        }, transactional: false);
    }

    /// <summary>
    /// The jobs whose keys run in order (spec 0104). Only for the tests of the order: a worker that knows one makes a
    /// statement more, which the tests that count statements would count.
    /// </summary>
    public static void AddOrdered(IServiceCollection services) {
        Add<OrderedJob>(services, "test.ordered", static d => d with {
            Key = static c => "ordered:" + ((OrderedJob)c).Key, InOrder = true, RetryPolicy = JobStoreRegistration.QuickRetry
        }, isolation: IsolationLevel.ReadUncommitted);
        Add<OrderedPastFailuresJob>(services, "test.ordered-past-failures", static d => d with {
            Key = static c => "past:" + ((OrderedPastFailuresJob)c).Key, InOrder = true, ContinueAfterFailure = true
        }, isolation: IsolationLevel.ReadUncommitted);
        Add<OrderedSerializableJob>(services, "test.ordered-serializable", static d => d with {
            Key = static c => "ordered:" + ((OrderedSerializableJob)c).Key, InOrder = true,
            RetryPolicy = JobStoreRegistration.QuickRetry
        }, isolation: IsolationLevel.Serializable);
    }

    /// <summary>
    /// The jobs of the whole application (spec 0070), registered as the generator registers a handler with
    /// <c>[OwnStore]</c>: <c>OwnStore</c> set, without a transaction.
    /// </summary>
    public static void AddAcross(IServiceCollection services) {
        Add<AcrossJob>(services, "test.across", static d => d with { OwnStore = true }, transactional: false);
        Add<AcrossKeyedJob>(services, "test.across-keyed",
            static d => d with { OwnStore = true, Key = static c => "item:" + ((AcrossKeyedJob)c).Key },
            transactional: false);
        Add<AcrossKeepJob>(services, "test.across-keep", static d => d with {
            OwnStore = true, WhenWaiting = WhenWaiting.Keep, Key = static c => "keep:" + ((AcrossKeepJob)c).Key,
            KeyScope = "keep", KeyValueType = typeof(string)
        }, transactional: false);
        Add<AcrossMergeJob>(services, "test.across-merge", static d => d with {
            OwnStore = true, WhenWaiting = WhenWaiting.Merge, Key = static c => "merge:" + ((AcrossMergeJob)c).Key,
            KeyScope = "merge", KeyValueType = typeof(string), Merge = static (_, next) => next
        }, transactional: false);
        Add<AcrossRetryJob>(services, "test.across-retry",
            static d => d with { OwnStore = true, RetryPolicy = JobStoreRegistration.QuickRetry }, transactional: false);
    }

    public static void Add<TCommand>(
        IServiceCollection services,
        string name,
        Func<JobDescriptor, JobDescriptor>? shape = null,
        bool transactional = true,
        IsolationLevel? isolation = null) where TCommand : class, ITestJob {
        var descriptor = new JobDescriptor {
            Name = name,
            Module = "JobTests",
            HandlerType = typeof(TestJobHandler<TCommand>),
            CommandType = typeof(TCommand),
            RunsInTransaction = transactional,
            Serialize = static (command, _) => JsonSerializer.Serialize((TCommand)command, TypeInfo<TCommand>()),
            Deserialize = static (json, _) => JsonSerializer.Deserialize(json, TypeInfo<TCommand>())!,
            DispatchAsync = static async (services, command, ct) => {
                var result = await services.GetRequiredService<IHandler<TCommand, Result>>()
                    .HandleAsync((TCommand)command, ct);
                return ResultInspection.TryGetError(result, out var error) ? error : null;
            }
        };
        services.AddSingleton(shape?.Invoke(descriptor) ?? descriptor);
        services.AddScoped<IHandler<TCommand, Result>>(sp => {
            var handler = new TestJobHandler<TCommand>(sp.GetRequiredService<JobScript>(),
                sp.GetRequiredService<JobHostKind>().Kind, sp, sp.GetRequiredService<IJobContext>());
            if (!transactional) return handler;

            return new TransactionDecorator<TCommand, Result>(
                new MessageCompletionDecorator<TCommand, Result>(handler, sp.GetService<IMessageContext>()),
                sp.GetRequiredService<IUnitOfWork>(),
                sp.GetServices<IUnitOfWorkFailureTranslator>(),
                sp.GetServices<IConcurrencyFailureClassifier>(),
                loggerFactory: sp.GetService<ILoggerFactory>(),
                declaration: new TransactionDeclaration(isolation, Retries: 0));
        });
    }

    private static JsonTypeInfo<T> TypeInfo<T>() {
        return (JsonTypeInfo<T>)TestJobsJsonContext.Default.GetTypeInfo(typeof(T))!;
    }
}

/// <summary>The handler of every test job: what it does is the script's.</summary>
internal sealed class TestJobHandler<TCommand>(JobScript script, StoreHost kind, IServiceProvider services, IJobContext context)
    : IHandler<TCommand, Result> where TCommand : class, ITestJob {
    public async ValueTask<Result> HandleAsync(TCommand request, CancellationToken ct) {
        return await script.RunAsync(new JobCall(request, services, kind, context, ct));
    }
}

/// <summary>No tenant from the call: the tests that share one database between tenants enter them themselves.</summary>
internal sealed class NoTenantResolver : ITenantResolver {
    public string? Resolve() => null;
}

/// <summary>The log lines of one node, for the warnings the worker must write.</summary>
public sealed class JobLogs : ILoggerProvider {
    public ConcurrentQueue<(LogLevel Level, string Category, string Message)> Entries { get; } = new();

    public bool Has(LogLevel level, string contains) {
        return Entries.Any(entry => entry.Level == level && entry.Message.Contains(contains, StringComparison.Ordinal));
    }

    public ILogger CreateLogger(string categoryName) {
        return new Logger(this, categoryName);
    }

    public void Dispose() {
        // Nothing to release.
    }

    private sealed class Logger(JobLogs logs, string category) : ILogger {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Debug;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) {
            // The exception's type and message too, so a test that reports the warnings says why.
            var message = formatter(state, exception);
            if (exception is not null) message += $" ({exception.GetType().Name}: {exception.Message})";
            logs.Entries.Enqueue((logLevel, category, message));
        }
    }
}
