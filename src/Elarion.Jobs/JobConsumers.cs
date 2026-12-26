using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Serialization;
using Elarion.AmbientTenant;
using Elarion.Queues;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Elarion.Jobs;

/// <summary>
/// The composed jobs as consumers of the queue (ADR-0268, point 12): a job is a message named after it, in one of the queues
/// it declares, and the queue claims, retries, orders and limits it by the job's own rules. Each end is written to the job's
/// record by <see cref="JobEndings"/>.
/// </summary>
internal sealed class JobConsumers : IQueueHandlerSource {
    /// <summary>How long a job may hold the command transaction before a warning (FR-027); a test shortens it.</summary>
    internal TimeSpan LongTransaction { get; set; } = TimeSpan.FromSeconds(30);

    private readonly JobRetryPolicies _policies;
    private readonly JobEndings _endings;
    private readonly JobEnds _ends;
    private readonly JobChangeFeed _changes;
    private readonly IElarionJsonSerialization _json;
    private readonly TimeProvider _time;
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<JobConsumers> _logger;
    private readonly IStoreLoop? _stores;

    public JobConsumers(JobCatalog catalog, JobRetryPolicies policies, JobEndings endings, JobEnds ends, JobChangeFeed changes,
        IElarionJsonSerialization json, TimeProvider time, IServiceScopeFactory scopes, ILogger<JobConsumers> logger,
        IStoreLoop? stores = null) {
        _policies = policies;
        _endings = endings;
        _ends = ends;
        _changes = changes;
        _json = json;
        _time = time;
        _scopes = scopes;
        _logger = logger;
        _stores = stores;
        Handlers = [.. catalog.All.Select(ConsumerOf)];
    }

    /// <inheritdoc />
    public IReadOnlyList<QueueHandlerDescriptor> Handlers { get; }

    private QueueHandlerDescriptor ConsumerOf(JobDescriptor job) {
        var policy = _policies.Of(job);
        return new QueueHandlerDescriptor {
            Name = JobMessages.NameOf(job.Name),
            Aliases = [.. job.Aliases.Select(JobMessages.NameOf)],
            Queues = [.. DeclaredQueues.Of(job)],
            OwnPlaces = job.Queue == EventJobs.Queue ? EventJobs.OwnPlaces : null,
            MaxAttempts = policy.Attempts,
            RetryDelay = failures => policy.DelayAfter(failures, Random.Shared.NextDouble),
            MaxPostponed = job.MaxPostponed,
            RunsAgainWhenLost = job.OnInterrupted != OnInterrupted.Fail,
            // The record says how a job ended; only a place in an order needs the message to stay.
            KeepDead = job is { InOrder: true, ContinueAfterFailure: false },
            ExclusiveKeys = job is { Key: not null, InOrder: false },
            InOrder = job.InOrder,
            ContinueAfterFailure = job.ContinueAfterFailure,
            OneWaiting = JobMessages.RuleOf(job),
            OpenAsync = (_, messages, _) => new ValueTask<object>(Open(job, messages[0])),
            DispatchAsync = (services, request, ct) => DispatchAsync(services, (JobAttempt)request, policy, ct),
            EndedAsync = _endings.EndedAsync,
            WaitsAgainAsync = _endings.WaitsAgainAsync
        };
    }

    private JobAttempt Open(JobDescriptor job, StoredMessage message) {
        try {
            return new JobAttempt(message.Id, job, job.Deserialize(message.Body, _json.Options), null);
        }
        catch (Exception ex) {
            _logger.LogError(ex, "The stored command of the job {JobId} ({JobName}) cannot be read.", message.Id, job.Name);
            // No error the queue tries again after: reading it once more would fail the same way.
            return new JobAttempt(message.Id, job, null,
                AppError.BusinessRule($"The stored command cannot be read: {ex.Message}", JobErrors.Unreadable));
        }
    }

    private async ValueTask<AppError?> DispatchAsync(IServiceProvider services, JobAttempt call, JobRetryPolicy policy, CancellationToken ct) {
        if (call.Unreadable is { } unreadable) return unreadable;

        var job = call.Job;
        var message = services.GetRequiredService<MessageRun>();
        await using var store = JobStores.OpenForRun(services);
        // The run of most jobs needs nothing of the record.
        var row = job.Schedule is not null || _changes.IsActive
            ? await JobEndings.ReadAsync(store, call.Id, ct).ConfigureAwait(false)
            : null;
        var running = row is null
            ? null
            : JobChange.Of(row, JobState.Running, store.Key) with { Attempts = row.Attempts + message.Attempt };
        if (running is not null) _changes.Changed(running);

        using var kept = new JobRunStore(store, call, _time, _logger, ApartAsync,
            running is null ? null : progress => _changes.Changed(running with { Progress = progress }));
        var run = services.GetRequiredService<JobRun>();
        run.Begin(call.Command!, call.Id, message, row?.PlannedFor, kept, _ends.Any && job.SerializeAnswer is not null);
        call.Run = run;
        // A schedule's job in a tenant's store runs once per tenant already: the loop across tenants of this scope refuses
        // inside it (spec 0069, FR-023). The application's own store has the key of no tenant: a job there is not marked.
        if (row?.ScheduleName is not null && store.Key.Length > 0) run.ScheduleInTenant = job.Name;

        using var limited = policy.Timeout is null ? null : CancellationTokenSource.CreateLinkedTokenSource(ct);
        limited?.CancelAfter(policy.Timeout!.Value);
        using var longTransaction = job.RunsInTransaction
            ? TimeProvider.System.CreateTimer(WarnLongTransaction, call, LongTransaction, Timeout.InfiniteTimeSpan)
            : null;
        try {
            return await job.DispatchAsync(services, call.Command!, limited?.Token ?? ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (limited is { IsCancellationRequested: true } && !ct.IsCancellationRequested) {
            _logger.LogWarning(ex, "The job {JobId} ({JobName}) ran longer than its timeout.", call.Id, job.Name);
            return AppError.Internal($"The attempt ran longer than its timeout of {policy.Timeout}.", JobErrors.Timeout);
        }
        finally {
            // No report is written after the handler returned; the one held back goes with the end (spec 0082, FR-022).
            kept.Dispose();
        }
    }

    // Another connection to the store the run's scope is on.
    private async Task<bool> ApartAsync(IServiceProvider run, Func<IServiceProvider, Task<bool>> write) {
        var label = TenantLabel.Read(run);
        await using var scope = (_stores is not null && label is null ? _stores.OwnStore : _scopes).CreateAsyncScope();
        using var tenant = TenantLabel.Enter(scope.ServiceProvider, label);
        return await write(scope.ServiceProvider).ConfigureAwait(false);
    }

    private void WarnLongTransaction(object? state) {
        var call = (JobAttempt)state!;
        _logger.LogWarning(
            "The job {JobId} ({JobName}) has held its command transaction for more than {Seconds} seconds. On SQLite it "
            + "blocks every other write meanwhile; long work belongs in a [NoTransaction] handler.",
            call.Id, call.Job.Name, LongTransaction.TotalSeconds);
    }
}
