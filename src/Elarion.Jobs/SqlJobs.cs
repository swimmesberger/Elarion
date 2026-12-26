using System.Diagnostics;
using Elarion.Abstractions;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Serialization;
using Elarion.AmbientTenant;
using Elarion.Pipeline;
using Elarion.Sql;
using Elarion.Sql.Stores;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Jobs;

/// <summary>
/// The application's <see cref="IJobs"/> on the scope's SQL session (ADR-0221, ADR-0145): an enqueue, a cancel and a
/// retry inside a unit of work run in its transaction and take effect when it commits, whether the handler's other
/// writes went through the session or an EF Core context on it; outside one each is stored when the call returns.
/// </summary>
/// <remarks>
/// <para>
/// <c>Add</c> inserts. <c>Keep</c> and <c>Replace</c> are one <c>INSERT … ON CONFLICT</c> on the unique index of waiting
/// rows, so two enqueues for one tenant, name and key leave one waiting job whatever their order; jobs of two tenants
/// of one database never meet under the rule. A job with former names first keeps or replaces a job that waits under
/// one of them, in one statement more. <c>Merge</c> reads the waiting row, under any of the job's names, with a row lock,
/// merges in code and updates, or inserts and starts over when another enqueue inserted first; outside a unit of work it
/// opens a transaction of its own for that.
/// </para>
/// <para>
/// An enqueue with a once-key (spec 0073) first inserts the key's rows into <c>elarion_job_once</c>, one per name of the
/// job, <c>ON CONFLICT DO NOTHING</c>; when one of them was there it answers that row's job and writes nothing else. On
/// PostgreSQL that is one statement, which reads the existing key in the same round trip; a key that a concurrent
/// enqueue committed while this one waited at the primary key is read by a second. When a rule gives another job than the
/// new row, a statement more points the keys at it. Outside a unit of work the key and the job are written in a
/// transaction of their own, because the key's reference to the job is checked when it commits.
/// </para>
/// <para>
/// The waiting job of a key is found and cancelled over the unique index of waiting rows, under the job's name and its
/// former ones, in the caller's label: the job an enqueue in the same scope would keep, replace or merge into. Finding
/// takes no row lock, so it never waits for a command that holds the row, and the claim never skips a job because a
/// page reads it.
/// </para>
/// <para>
/// The node's own worker is woken after the commit. When it cannot start a job that is due, because the node runs no jobs
/// or has no free place, the workers of other nodes are woken by a hint after the commit, on PostgreSQL (spec 0073);
/// otherwise, and when a hint is lost, an enqueue on another node is found by its next poll.
/// </para>
/// <para>
/// A call in a tenant finds only jobs of that tenant's label (FR-051): <c>GetAsync</c>, <c>CancelAsync</c> and
/// <c>RetryAsync</c> add it to their condition, so a job of another tenant is neither read nor written. A call without a
/// label, in no tenant or in the system scope, adds nothing.
/// </para>
/// <para>
/// A job of the application's own store (<see cref="JobDescriptor.OwnStore"/>, spec 0070) is stored without a label. Where
/// the host keeps stores apart it is written to that store, and the calls that read and change jobs work there in a scope
/// without a label (<see cref="JobStores"/>); on one database nothing else changes, and no call sends a statement more.
/// </para>
/// </remarks>
internal sealed class SqlJobs(
    ISqlSession session,
    ISqlDatabase database,
    JobCatalog catalog,
    IElarionJsonSerialization json,
    TimeProvider time,
    JobWakeUp wakeUp,
    IServiceProvider services,
    JobEnds ends) : IJobs, IJobStore {
    private const int MergeRounds = 5;

    /// <inheritdoc />
    public ValueTask<EnqueuedJob> EnqueueAsync<TCommand>(TCommand command, CancellationToken ct = default)
        where TCommand : class, ICommand {
        return EnqueueAsync(command, new JobOptions(), ct);
    }

    /// <inheritdoc />
    public async ValueTask<EnqueuedJob> EnqueueAsync<TCommand>(TCommand command, JobOptions options,
        CancellationToken ct = default) where TCommand : class, ICommand {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(options);
        if (options.OnceKey is { Length: 0 })
            throw new ArgumentException(
                "A once-key is not empty: name what makes the enqueue unique (an event's id), or leave JobOptions.OnceKey "
                + "null to enqueue every time.", nameof(options));

        if (options is { DueAt: not null, Delay: not null })
            throw new ArgumentException(
                "A job is due at a time or after a delay, not both: set JobOptions.DueAt or JobOptions.Delay.",
                nameof(options));

        if (options.Role is { } role && (string.IsNullOrWhiteSpace(role) || role.Length > JobRoles.MaxLength))
            throw new ArgumentException(
                $"The role of a job is the name of a role lease, not blank and at most {JobRoles.MaxLength} characters long; "
                + "leave JobOptions.Role null for a job every node may run.", nameof(options));

        var descriptor = catalog.For(typeof(TCommand));
        // Spec 0084, FR-003: before anything is stored, also the key of a once-key.
        var queue = DeclaredQueues.Choose(descriptor, options.Queue, nameof(options));
        var now = time.GetUtcNow();
        var due = options.DueAt?.ToUniversalTime() ?? now + (options.Delay ?? TimeSpan.Zero);
        var row = NewRow(descriptor, command, json.Options, now, due,
            services.GetService(typeof(ICurrentUser)) is ICurrentUser { IsAuthenticated: true } user ? user.UserId : null,
            // The run enters the tenant of the enqueue; one of the system scope or of no tenant names none (ADR-0190), and
            // a job of the application's own store none either, whoever enqueued it (spec 0070, FR-001).
            descriptor.OwnStore ? null : TenantLabel.Read(services), queue: queue, role: options.Role);

        await using var store = JobStores.Open(services, session, database, descriptor.OwnStore, descriptor);
        if (options.OnceKey is { } onceKey) {
            var once = await EnqueueOnceAsync(store, row, descriptor, command, onceKey, ct).ConfigureAwait(false);
            if (once.Outcome != EnqueueOutcome.AlreadyEnqueued && descriptor.InOrder)
                await OrderChangedAsync(store, ct).ConfigureAwait(false);
            if (once.Outcome != EnqueueOutcome.AlreadyEnqueued) EnqueuedAfterCommit(store, row.Queue, row.DueOnUtc, row.Role);
            if (once.Outcome == EnqueueOutcome.Created) ChangedAfterCommit(store, JobChange.Of(row, store.Key));
            return once;
        }

        var enqueued = descriptor.WhenWaiting switch {
            WhenWaiting.Keep or WhenWaiting.Replace => await UpsertAsync(store, row, descriptor, ct).ConfigureAwait(false),
            WhenWaiting.Merge => await MergeAsync(store, row, descriptor, command, ct).ConfigureAwait(false),
            _ => await InsertAsync(store, row, ct).ConfigureAwait(false)
        };
        if (descriptor.InOrder) await OrderChangedAsync(store, ct).ConfigureAwait(false);
        EnqueuedAfterCommit(store, row.Queue, row.DueOnUtc, row.Role);
        // Spec 0082, FR-028: a new job. A job that was kept, replaced or merged into waited and still waits.
        if (enqueued.Outcome == EnqueueOutcome.Created) ChangedAfterCommit(store, JobChange.Of(row, store.Key));
        return enqueued;
    }

    /// <inheritdoc />
    public JobDescriptor? Find(Type commandType) {
        ArgumentNullException.ThrowIfNull(commandType);
        return catalog.TryFor(commandType, out var descriptor) ? descriptor : null;
    }

    /// <inheritdoc />
    public async ValueTask<EnqueuedJob> EnqueueAsync(object command, Guid id, Guid parentId, CancellationToken ct = default) {
        ArgumentNullException.ThrowIfNull(command);
        var descriptor = catalog.For(command.GetType());
        var now = time.GetUtcNow();
        var row = NewRow(descriptor, command, json.Options, now, now, enqueuedBy: null,
            descriptor.OwnStore ? null : TenantLabel.Read(services)) with { Id = id, ParentId = parentId };
        await using var store = JobStores.Open(services, session, database, descriptor.OwnStore, descriptor);
        await using var unit = await store.Services.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, ct)
            .ConfigureAwait(false);
        var enqueued = await EnqueueInTransactionAsync(store.Session, store.Tables, row, descriptor, command, json.Options, ct)
            .ConfigureAwait(false);
        if (descriptor.InOrder) await OrderChangedAsync(store, ct).ConfigureAwait(false);
        EnqueuedAfterCommit(store, row.Queue, row.DueOnUtc, row.Role);
        if (enqueued.Outcome == EnqueueOutcome.Created) ChangedAfterCommit(store, JobChange.Of(row, store.Key));
        await unit.CommitAsync(ct).ConfigureAwait(false);
        return enqueued;
    }

    /// <inheritdoc />
    public async ValueTask<int> DeleteEndedAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default) {
        ArgumentNullException.ThrowIfNull(ids);
        if (ids.Count == 0) return 0;

        await using var store = OpenForCaller();
        return await store.Session.ExecuteAsync(
                $"""
                 DELETE FROM {store.Tables.Jobs}
                 WHERE id IN {ids} AND state NOT IN ({JobStates.Waiting}, {JobStates.Running}){TenantLabel.Matches(TenantLabel.Read(services))}
                 """,
                ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<JobInfo?> GetAsync(Guid id, CancellationToken ct = default) {
        await using var store = OpenForCaller();
        var row = await FindAsync(store, id, TenantLabel.Read(services), ct).ConfigureAwait(false);
        return row?.ToInfo(catalog);
    }

    /// <inheritdoc />
    public async ValueTask<JobCancelOutcome> CancelAsync(Guid id, CancellationToken ct = default) {
        var now = time.GetUtcNow();
        var tenant = TenantLabel.Read(services);
        var ofCaller = TenantLabel.Matches(tenant);
        await using var store = OpenForCaller();
        await using var unit = await EndsUnitAsync(store, ct).ConfigureAwait(false);
        // Also a failed or interrupted job that holds its place in an ordered key: skipped, so the next one goes on.
        var cancelled = await store.Session.ExecuteAsync(
                $"""
                 UPDATE {store.Tables.Jobs} SET state = {JobStates.Cancelled}, ended_on_utc = {now}
                 WHERE id = {id} AND (state = {JobStates.Waiting}
                   OR (state IN ({JobStates.Failed}, {JobStates.Interrupted}) AND order_no > 0)){ofCaller}
                 """,
                ct)
            .ConfigureAwait(false);
        if (cancelled == 1) {
            // The next job of an ordered key may be due now, which only the store knows.
            if (catalog.All.Any(static job => job.InOrder)) {
                await OrderChangedAsync(store, ct).ConfigureAwait(false);
                WakeAfterCommit(store.Session, store.Services, wakeUp);
            }

            await CancelledAsync(store, id, ct).ConfigureAwait(false);
            if (unit is not null) await unit.CommitAsync(ct).ConfigureAwait(false);
            return JobCancelOutcome.Cancelled;
        }

        // The cancel request is the one write to the row of a running job besides its end. A transactional job under
        // repeatable read or serializable then fails to finish and runs again, or stops for the request (ADR-0147).
        var requested = await store.Session.ExecuteAsync(
                $"""
                 UPDATE {store.Tables.Jobs} SET cancel_requested = {true}
                 WHERE id = {id} AND state = {JobStates.Running}{ofCaller}
                 """,
                ct)
            .ConfigureAwait(false);
        if (requested == 1) {
            WakeAfterCommit(store.Session, store.Services, wakeUp);
            if (unit is not null) await unit.CommitAsync(ct).ConfigureAwait(false);
            return JobCancelOutcome.StopRequested;
        }

        return await FindAsync(store, id, tenant, ct).ConfigureAwait(false) is null
            ? JobCancelOutcome.NotFound
            : JobCancelOutcome.AlreadyEnded;
    }

    /// <inheritdoc />
    public async ValueTask<JobRetryOutcome> RetryAsync(Guid id, CancellationToken ct = default) {
        // A job of another tenant is not found, so nothing else of it is read; its tenant never changes, so the write
        // below needs no condition of its own.
        await using var store = OpenForCaller();
        var on = store.Session;
        var row = await FindAsync(store, id, TenantLabel.Read(services), ct).ConfigureAwait(false);
        if (row is null) return JobRetryOutcome.NotFound;

        if (row.State is not (JobStates.Failed or JobStates.Interrupted or JobStates.Cancelled))
            return JobRetryOutcome.NotRetryable;

        var provider = await JobStatements.ProviderOfAsync(on, ct).ConfigureAwait(false);
        catalog.TryGetByName(row.Name, out var descriptor);
        if (row.SingleWaiting
            && await JobStatements.SingleWaitingAsync(on, provider, store.Tables, row.TenantId,
                    JobStatements.NamesOf(descriptor, row.Name), row.JobKey, row.Id, ct)
                .ConfigureAwait(false) is not null)
            return JobRetryOutcome.NewerWaits;

        var now = time.GetUtcNow();
        var updated = 0;
        // Under its current name, as a job that waits again after a run (JobRules.EndAsync says why).
        var waitsAs = row.SingleWaiting && descriptor is not null ? descriptor.Name : row.Name;
        // A newer job that an enqueue inserted since the check is the unique index's to say.
        var written = await JobStatements.TryUniqueAsync(on, async token => updated = await on.ExecuteAsync(
                $"""
                 UPDATE {store.Tables.Jobs}
                 SET state = {JobStates.Waiting}, due_on_utc = {now}, failures = 0, losses = 0, error = NULL,
                     ended_on_utc = NULL, cancel_requested = {false}, worker_id = NULL, name = {waitsAs},
                     order_no = CASE WHEN order_no < 0 THEN {JobOrder.AskForPlace} ELSE order_no END,
                     {JobStatements.ClearPostponement}
                 WHERE id = {id} AND state = {row.State}
                 """,
                token).ConfigureAwait(false), ct)
            .ConfigureAwait(false);
        if (!written) return JobRetryOutcome.NewerWaits;

        if (updated == 0) return JobRetryOutcome.NotRetryable;

        if (row.OrderNo is not null) await OrderChangedAsync(store, ct).ConfigureAwait(false);
        // Due now, as a new job: the same wake-up.
        EnqueuedAfterCommit(store, row.Queue, now, row.Role);
        ChangedAfterCommit(store, JobChange.Of(row, store.Key) with {
            Name = waitsAs, State = JobStates.Waiting, EndedAt = null, Postponed = false
        });
        return JobRetryOutcome.Waiting;
    }

    /// <inheritdoc />
    public ValueTask<JobInfo?> FindWaitingAsync<TCommand>(string key, CancellationToken ct = default)
        where TCommand : class, ICommand {
        ArgumentNullException.ThrowIfNull(key);
        return FindWaitingAsync(WaitingKey<TCommand>(typeof(string), key), ct);
    }

    /// <inheritdoc />
    public ValueTask<JobInfo?> FindWaitingAsync<TCommand>(Guid key, CancellationToken ct = default)
        where TCommand : class, ICommand {
        return FindWaitingAsync(WaitingKey<TCommand>(typeof(Guid), ExclusiveLocks.Key(key)), ct);
    }

    /// <inheritdoc />
    public ValueTask<JobInfo?> FindWaitingAsync<TCommand>(long key, CancellationToken ct = default)
        where TCommand : class, ICommand {
        return FindWaitingAsync(WaitingKey<TCommand>(typeof(long), ExclusiveLocks.Key(key)), ct);
    }

    /// <inheritdoc />
    public ValueTask<CancelWaitingOutcome> CancelWaitingAsync<TCommand>(string key, CancellationToken ct = default)
        where TCommand : class, ICommand {
        ArgumentNullException.ThrowIfNull(key);
        return CancelWaitingAsync(WaitingKey<TCommand>(typeof(string), key), ct);
    }

    /// <inheritdoc />
    public ValueTask<CancelWaitingOutcome> CancelWaitingAsync<TCommand>(Guid key, CancellationToken ct = default)
        where TCommand : class, ICommand {
        return CancelWaitingAsync(WaitingKey<TCommand>(typeof(Guid), ExclusiveLocks.Key(key)), ct);
    }

    /// <inheritdoc />
    public ValueTask<CancelWaitingOutcome> CancelWaitingAsync<TCommand>(long key, CancellationToken ct = default)
        where TCommand : class, ICommand {
        return CancelWaitingAsync(WaitingKey<TCommand>(typeof(long), ExclusiveLocks.Key(key)), ct);
    }

    // The job and the stored key of a waiting job of TCommand: the check the build makes (ELJOB012), for a call it could
    // not judge, and the key's text as the job's generated key code writes it (scope:value).
    private (JobDescriptor Descriptor, string Key) WaitingKey<TCommand>(Type valueType, string value)
        where TCommand : class, ICommand {
        var descriptor = catalog.For(typeof(TCommand));
        if (descriptor.WhenWaiting == WhenWaiting.Add)
            throw new InvalidOperationException(
                $"The waiting job of the command '{typeof(TCommand).FullName}' cannot be found or cancelled by its key: its "
                + $"job '{descriptor.Name}' is declared with WhenWaiting.Add, so many of its jobs may wait under one key. "
                + "Declare WhenWaiting.Keep, Replace or Merge, or cancel a job by the id its enqueue answered.");

        if (descriptor is not { KeyScope: { } scope, KeyValueType: { } keyType })
            throw new InvalidOperationException(
                $"The waiting job of the command '{typeof(TCommand).FullName}' cannot be found or cancelled by a key: its "
                + $"job '{descriptor.Name}' declares no [JobKey] with a member, so no value names its job. Add "
                + "[JobKey(\"scope\", nameof(Command.Member))] to its handler.");

        if (keyType != valueType)
            throw new InvalidOperationException(
                $"The waiting job of the command '{typeof(TCommand).FullName}' is looked for by a key of type "
                + $"'{valueType.Name}', but the [JobKey] of its job '{descriptor.Name}' is of type '{keyType.Name}'. Pass "
                + "the value of the command's key member.");

        return (descriptor, scope + ":" + value);
    }

    // FR-006: a plain read, without a row lock, so it never waits for a command that holds the row, and the claim, which
    // skips locked rows, never skips the job because a page reads it.
    private async ValueTask<JobInfo?> FindWaitingAsync((JobDescriptor Descriptor, string Key) waiting,
        CancellationToken ct) {
        await using var store = OpenForCaller();
        var row = await store.Session.QueryFirstOrDefaultAsync<JobRow>(
                $"""
                 SELECT {JobStatements.Columns} FROM {store.Tables.Jobs}
                 WHERE {WaitingOf(waiting.Descriptor, waiting.Key, TenantLabel.Read(services))}
                 ORDER BY due_on_utc, id
                 LIMIT 1
                 """,
                ct)
            .ConfigureAwait(false);
        return row?.ToInfo(catalog);
    }

    // FR-007: one statement in the common case; a second read only when nothing waited, to tell a job that runs from none.
    // Every waiting job of the key is cancelled: there is one, or, while an old and a new node enqueued at once across a
    // rename, one per stored name.
    private async ValueTask<CancelWaitingOutcome> CancelWaitingAsync((JobDescriptor Descriptor, string Key) waiting,
        CancellationToken ct) {
        var tenant = TenantLabel.Read(services);
        var now = time.GetUtcNow();
        await using var store = OpenForCaller();
        await using var unit = await EndsUnitAsync(store, ct).ConfigureAwait(false);
        // The queue of each: a job waits in any queue its job declares (spec 0084).
        var cancelled = await store.Session.QueryAsync<JobChangeRow>(
                $"""
                 UPDATE {store.Tables.Jobs} SET state = {JobStates.Cancelled}, ended_on_utc = {now}
                 WHERE {WaitingOf(waiting.Descriptor, waiting.Key, tenant)}
                 RETURNING {JobChangeRow.Columns}
                 """,
                ct)
            .ConfigureAwait(false);
        if (cancelled.Count > 0) {
            if (JobTelemetry.Ended.Enabled)
                CountCancelled(store, waiting.Descriptor.Name, [.. cancelled.Select(static row => row.Queue)]);
            foreach (var row in cancelled) ChangedAfterCommit(store, JobChange.Of(row, store.Key));
            if (unit is not null) {
                foreach (var row in cancelled)
                    if (await store.Tables.FindAsync(store.Session, row.Id, ct).ConfigureAwait(false) is { } job)
                        await ends.TellAsync(store.Services, job, job.State, null, null, ct).ConfigureAwait(false);
                await unit.CommitAsync(ct).ConfigureAwait(false);
            }

            return CancelWaitingOutcome.Cancelled;
        }

        var names = JobStatements.NamesOf(waiting.Descriptor, waiting.Descriptor.Name);
        // Over the unique index of running keys.
        var running = await store.Session.QueryValueAsync<bool>(
                $"""
                 SELECT EXISTS (
                     SELECT 1 FROM {store.Tables.Jobs}
                     WHERE job_key = {waiting.Key} AND state = 'running' AND coalesce(tenant_id, '') = {tenant ?? ""}
                       AND name IN {names})
                 """,
                ct)
            .ConfigureAwait(false);
        return running ? CancelWaitingOutcome.Running : CancelWaitingOutcome.NotFound;
    }

    // The waiting job of a key under its job's rule, as the unique index of waiting rows holds it: the caller's label (the
    // one an enqueue in the same scope writes), the job's name or a former one, and the key (FR-009).
    private static SqlStatement WaitingOf(JobDescriptor descriptor, string key, string? tenant) {
        var names = JobStatements.NamesOf(descriptor, descriptor.Name);
        return new SqlStatement(
            $"""
             coalesce(tenant_id, '') = {tenant ?? ""} AND name IN {names} AND coalesce(job_key, '') = {key}
               AND {JobStatements.WaitingSingle}
             """);
    }

    // The transaction an end by a call commits in with what its observers write; none where nobody is told of an end.
    private async ValueTask<IUnitOfWorkScope?> EndsUnitAsync(JobStoreCall store, CancellationToken ct) {
        return ends.Any
            ? await store.Services.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, ct).ConfigureAwait(false)
            : null;
    }

    private JobStoreCall OpenForCaller() {
        return JobStores.OpenForCaller(services, session, database);
    }

    /// <summary>
    /// The job with the id, if the caller sees it (FR-051): a job of another label, or of none, does not exist for a
    /// caller with a label (ADR-0224). One statement either way. The Jobs module reads a job through it too (spec 0082).
    /// </summary>
    internal static async Task<JobRow?> FindAsync(JobStoreCall store, Guid id, string? tenant, CancellationToken ct) {
        if (tenant is null) return await store.Tables.FindAsync(store.Session, id, ct).ConfigureAwait(false);

        return await store.Session.QueryFirstOrDefaultAsync<JobRow>(
                $"SELECT {JobStatements.Columns} FROM {store.Tables.Jobs} WHERE id = {id}{TenantLabel.Matches(tenant)}", ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// The row of a new job of <paramref name="descriptor"/>: what every enqueue writes, by a caller or by a schedule. A
    /// schedule's job waits in the job's queue; a caller's in <paramref name="queue"/>, which the job declares (spec 0084).
    /// </summary>
    internal static JobRow NewRow(JobDescriptor descriptor, object command, System.Text.Json.JsonSerializerOptions json,
        DateTimeOffset now, DateTimeOffset due, string? enqueuedBy, string? tenantId, DateTimeOffset? plannedFor = null,
        string? scheduleName = null, string? queue = null, string? role = null) {
        return new JobRow {
            Id = Guid.CreateVersion7(),
            Name = descriptor.Name,
            JobKey = descriptor.Key?.Invoke(command),
            Queue = queue ?? descriptor.Queue,
            Command = descriptor.Serialize(command, json),
            State = JobStates.Waiting,
            SingleWaiting = descriptor.WhenWaiting != WhenWaiting.Add,
            DueOnUtc = due,
            Attempt = 0,
            Failures = 0,
            Losses = 0,
            CancelRequested = false,
            EnqueuedOnUtc = now,
            TraceParent = Activity.Current?.Id,
            EnqueuedBy = enqueuedBy,
            TenantId = tenantId,
            PlannedFor = plannedFor,
            ScheduleName = scheduleName,
            Role = role,
            // The table's trigger gives the place, under the key's lock (spec 0104).
            OrderNo = descriptor.InOrder ? JobOrder.AskForPlace : null,
            OrderContinues = descriptor.ContinueAfterFailure
        };
    }

    /// <summary>
    /// Enqueues <paramref name="row"/> by its job's <c>WhenWaiting</c> rule on <paramref name="on"/>, an open
    /// transaction: the enqueue of a schedule, inside the claim (spec 0069), through the code of every enqueue.
    /// </summary>
    internal static async Task<EnqueuedJob> EnqueueInTransactionAsync(ISqlStatementSession on, JobTables tables,
        JobRow row, JobDescriptor descriptor, object command, System.Text.Json.JsonSerializerOptions json,
        CancellationToken ct) {
        switch (descriptor.WhenWaiting) {
            case WhenWaiting.Keep or WhenWaiting.Replace:
                return await UpsertAsync(on, tables, row, descriptor, ct).ConfigureAwait(false);
            case WhenWaiting.Merge:
                return await MergeAsync(on, tables, row, descriptor, command, json, ct).ConfigureAwait(false);
            default:
                await tables.InsertAsync(on, row, ct).ConfigureAwait(false);
                return new EnqueuedJob { Id = row.Id, Outcome = EnqueueOutcome.Created };
        }
    }

    // Spec 0073, FR-001 to FR-004: the key's rows and the job commit together, in the caller's unit of work or in a
    // transaction of its own, because the key's reference to the job is checked at the commit.
    private async Task<EnqueuedJob> EnqueueOnceAsync(JobStoreCall store, JobRow row, JobDescriptor descriptor,
        object command, string onceKey, CancellationToken ct) {
        if (store.Session.CurrentTransaction is not null)
            return await EnqueueOnceAsync(store.Session, store.Tables, row, descriptor, command, onceKey, json.Options, ct)
                .ConfigureAwait(false);

        await using var transaction = await store.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var answer = await EnqueueOnceAsync(transaction, store.Tables, row, descriptor, command, onceKey, json.Options, ct)
            .ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return answer;
    }

    private static async Task<EnqueuedJob> EnqueueOnceAsync(ISqlStatementSession on, JobTables tables, JobRow row,
        JobDescriptor descriptor, object command, string onceKey, System.Text.Json.JsonSerializerOptions json,
        CancellationToken ct) {
        var tenant = row.TenantId ?? "";
        // In one order on every node, so two enqueues of a renamed job wait for each other at the first name, never in a
        // circle; an old node writes only the former name, and the two meet on it.
        string[] names = [descriptor.Name, .. descriptor.Aliases];
        Array.Sort(names, StringComparer.Ordinal);
        if (await ClaimOnceKeyAsync(on, tables.Once, tenant, names, onceKey, row.Id, ct).ConfigureAwait(false) is { } first)
            return new EnqueuedJob { Id = first, Outcome = EnqueueOutcome.AlreadyEnqueued };

        var enqueued = await EnqueueInTransactionAsync(on, tables, row, descriptor, command, json, ct)
            .ConfigureAwait(false);
        // Kept for, replaced or merged into a job that waited: the keys point to that job, not to the row never written.
        if (enqueued.Id != row.Id)
            await on.ExecuteAsync(
                    $"""
                     UPDATE {tables.Once} SET job_id = {enqueued.Id}
                     WHERE tenant_id = {tenant} AND name IN {names} AND once_key = {onceKey} AND job_id = {row.Id}
                     """,
                    ct)
                .ConfigureAwait(false);

        return enqueued;
    }

    // Writes the key's rows for the new job, and answers null when they were all new, or the id of the job an earlier
    // enqueue of the key took. A concurrent enqueue of the key waits at the primary key for the first one's commit, and
    // takes the key when the first rolls back.
    private static async Task<Guid?> ClaimOnceKeyAsync(ISqlStatementSession on, SqlStatement onceTable, string tenant,
        string[] names, string onceKey, Guid newId, CancellationToken ct) {
        var rows = SqlStatement.Empty;
        for (var index = 0; index < names.Length; index++)
            rows += new SqlStatement(
                $"{(index == 0 ? SqlStatement.Empty : Comma)}({tenant}, {names[index]}, {onceKey}, {newId})");

        Guid? first;
        bool someInserted;
        if (await JobStatements.ProviderOfAsync(on, ct).ConfigureAwait(false) == StoreProvider.PostgreSql) {
            // One round trip for a new and for a repeated key: the read sees the rows that were there when the statement
            // began, never its own. Guid.Empty: a row that another enqueue committed while this one waited at it, or a
            // key that only some names had (across a rename), which the statements below finish.
            var answer = await on.QueryValueAsync<Guid>(
                    $"""
                     WITH inserted AS (
                         INSERT INTO {onceTable} (tenant_id, name, once_key, job_id) VALUES {rows}
                         ON CONFLICT DO NOTHING
                         RETURNING 1),
                     counted AS (SELECT count(*) AS n FROM inserted)
                     SELECT CASE
                         WHEN (SELECT n FROM counted) = {names.Length} THEN {newId}
                         WHEN (SELECT n FROM counted) = 0 THEN coalesce(
                             (SELECT job_id FROM {onceTable}
                              WHERE tenant_id = {tenant} AND name IN {names} AND once_key = {onceKey}
                              LIMIT 1), {Guid.Empty})
                         ELSE {Guid.Empty} END
                     """,
                    ct)
                .ConfigureAwait(false);
            if (answer == newId) return null;

            first = answer == Guid.Empty ? null : answer;
            someInserted = first is null;
        }
        else {
            // SQLite has no INSERT in a WITH; it has one writer at a time, so nobody commits the key in between.
            var inserted = await on.ExecuteAsync(
                    $"INSERT INTO {onceTable} (tenant_id, name, once_key, job_id) VALUES {rows} ON CONFLICT DO NOTHING", ct)
                .ConfigureAwait(false);
            if (inserted == names.Length) return null;

            first = null;
            someInserted = inserted > 0;
        }

        first ??= await on.QueryValueOrDefaultAsync<Guid?>(
                $"""
                 SELECT job_id FROM {onceTable}
                 WHERE tenant_id = {tenant} AND name IN {names} AND once_key = {onceKey} AND job_id <> {newId}
                 LIMIT 1
                 """,
                ct)
            .ConfigureAwait(false);
        if (first is null)
            // The rows that stood in the way were deleted since: their job was purged in between.
            throw new InvalidOperationException(
                $"The once-key '{onceKey}' could not be taken: the job it named was deleted while this enqueue ran. Enqueue "
                + "again.");

        // Across a rename only some names may have had the key: the rows this enqueue added point to the same job.
        if (names.Length > 1 && someInserted)
            await on.ExecuteAsync(
                    $"""
                     UPDATE {onceTable} SET job_id = {first.Value}
                     WHERE tenant_id = {tenant} AND name IN {names} AND once_key = {onceKey} AND job_id = {newId}
                     """,
                    ct)
                .ConfigureAwait(false);

        return first;
    }

    private static readonly SqlStatement Comma = SqlStatement.Verbatim(", ");

    private static async Task<EnqueuedJob> InsertAsync(JobStoreCall store, JobRow row, CancellationToken ct) {
        await store.Tables.InsertAsync(store.Session, row, ct).ConfigureAwait(false);
        return new EnqueuedJob { Id = row.Id, Outcome = EnqueueOutcome.Created };
    }

    // One statement on the unique index of waiting rows: whoever inserts first creates, the other keeps or replaces. A
    // renamed job first looks for a job that waits under a former name.
    private static async Task<EnqueuedJob> UpsertAsync(JobStoreCall store, JobRow row, JobDescriptor descriptor,
        CancellationToken ct) {
        if (store.Session.CurrentTransaction is not null
            || await JobStatements.ProviderOfAsync(store.Session, ct).ConfigureAwait(false) != StoreProvider.Sqlite)
            return await UpsertAsync(store.Session, store.Tables, row, descriptor, ct).ConfigureAwait(false);

        // Microsoft.Data.Sqlite waits for a busy database while it begins a transaction, but not while it reads the rows
        // of a statement that returns some: outside a unit of work the upsert runs in a write transaction of its own.
        await using var transaction = await store.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var answer = await UpsertAsync(transaction, store.Tables, row, descriptor, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return answer;
    }

    private static async Task<EnqueuedJob> UpsertAsync(ISqlStatementSession on, JobTables tables, JobRow row,
        JobDescriptor descriptor, CancellationToken ct) {
        var rule = descriptor.WhenWaiting;
        if (descriptor.Aliases.Count > 0
            && await UpdateUnderFormerNameAsync(on, tables, row, rule, descriptor.Aliases, ct).ConfigureAwait(false) is
                { } former)
            return new EnqueuedJob {
                Id = former, Outcome = rule == WhenWaiting.Keep ? EnqueueOutcome.Kept : EnqueueOutcome.Replaced
            };

        var update = rule == WhenWaiting.Keep ? tables.IsDefault ? KeepDefault : KeepOwn : ReplaceWaiting;
        var id = await on.QueryValueAsync<Guid>(
                $"""
                 {tables.Insert(row)}
                 {JobStatements.SingleWaitingConflict}
                 DO UPDATE SET {update}
                 RETURNING id
                 """,
                ct)
            .ConfigureAwait(false);
        return new EnqueuedJob {
            Id = id,
            Outcome = id == row.Id ? EnqueueOutcome.Created
                : rule == WhenWaiting.Keep ? EnqueueOutcome.Kept
                : EnqueueOutcome.Replaced
        };
    }

    // The update of a job that waits, by the rule Keep: an upsert names the table of the row that stands in the way. A
    // postponed job keeps its time (spec 0092, FR-003): its service is busy until then, and its postponed time counts the
    // whole delay.
    private static readonly SqlStatement KeepDefault = SqlStatement.Verbatim(
        "due_on_utc = CASE WHEN NOT elarion_jobs.postponed "
        + "AND excluded.due_on_utc < elarion_jobs.due_on_utc THEN excluded.due_on_utc "
        + "ELSE elarion_jobs.due_on_utc END");

    private static readonly SqlStatement KeepOwn = SqlStatement.Verbatim(
        "due_on_utc = CASE WHEN NOT elarion_catalog_jobs.postponed "
        + "AND excluded.due_on_utc < elarion_catalog_jobs.due_on_utc THEN excluded.due_on_utc "
        + "ELSE elarion_catalog_jobs.due_on_utc END");

    // A new command clears what the job that waited saved and reported for the old one (spec 0082), and takes the queue
    // of the new enqueue (spec 0084, FR-007).
    private static readonly SqlStatement ReplaceWaiting = SqlStatement.Verbatim(
        "command = excluded.command, due_on_utc = excluded.due_on_utc, queue = excluded.queue, role = excluded.role, failures = 0, losses = 0, "
        + "error = NULL, "
        + "trace_parent = excluded.trace_parent, enqueued_by = excluded.enqueued_by, saved_state = NULL, "
        + "progress_percent = NULL, progress_text = NULL, progress_on_utc = NULL, "
        + JobStatements.ClearPostponementText);

    // FR-014 across a rename: keeps or replaces a job that waits under one of the former names, and answers its id; null
    // when none waits. One statement: the row lock decides between enqueues of nodes that know the new name, which all
    // find the row here. The row keeps the name it is stored under, so a node of the former version, which does not know
    // the new name and leaves its jobs alone (FR-020), still runs it. A job that starts to wait takes the current name
    // instead (JobRules.EndAsync says why).
    private static async Task<Guid?> UpdateUnderFormerNameAsync(ISqlStatementSession on, JobTables tables, JobRow row,
        WhenWaiting rule, IReadOnlyList<string> aliases, CancellationToken ct) {
        var tenantText = row.TenantId ?? "";
        var keyText = row.JobKey ?? "";
        var update = rule == WhenWaiting.Keep
            ? new SqlStatement(
                $"""
                 due_on_utc = CASE WHEN NOT postponed AND {row.DueOnUtc} < due_on_utc THEN {row.DueOnUtc}
                     ELSE due_on_utc END
                 """)
            : new SqlStatement(
                $"""
                 command = {row.Command}, due_on_utc = {row.DueOnUtc}, queue = {row.Queue}, role = {row.Role}, failures = 0, losses = 0,
                 error = NULL, trace_parent = {row.TraceParent}, enqueued_by = {row.EnqueuedBy},
                 {JobStatements.ClearProgressAndState}, {JobStatements.ClearPostponement}
                 """);
        return await on.QueryValueOrDefaultAsync<Guid?>(
                $"""
                 UPDATE {tables.Jobs} SET {update}
                 WHERE id = (
                     SELECT id FROM {tables.Jobs}
                     WHERE coalesce(tenant_id, '') = {tenantText} AND name IN {aliases}
                       AND coalesce(job_key, '') = {keyText} AND state = {JobStates.Waiting} AND single_waiting = {true}
                     LIMIT 1)
                   AND state = {JobStates.Waiting}
                 RETURNING id
                 """,
                ct)
            .ConfigureAwait(false);
    }

    private async Task<EnqueuedJob> MergeAsync(JobStoreCall store, JobRow row, JobDescriptor descriptor, object command,
        CancellationToken ct) {
        if (store.Session.CurrentTransaction is not null)
            return await MergeAsync(store.Session, store.Tables, row, descriptor, command, json.Options, ct)
                .ConfigureAwait(false);

        // The read, the merge and the write commit together, or two merges outside a unit of work could lose one.
        await using var transaction = await store.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var merged = await MergeAsync(transaction, store.Tables, row, descriptor, command, json.Options, ct)
            .ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return merged;
    }

    private static async Task<EnqueuedJob> MergeAsync(ISqlStatementSession on, JobTables tables, JobRow row,
        JobDescriptor descriptor, object command, System.Text.Json.JsonSerializerOptions json, CancellationToken ct) {
        var provider = await JobStatements.ProviderOfAsync(on, ct).ConfigureAwait(false);
        // A job that waits under a former name is merged into and keeps that name (UpdateUnderFormerNameAsync says why).
        var names = JobStatements.NamesOf(descriptor, row.Name);
        for (var round = 0; round < MergeRounds; round++) {
            var waiting = await JobStatements.SingleWaitingAsync(on, provider, tables, row.TenantId, names, row.JobKey, null,
                    ct)
                .ConfigureAwait(false);
            if (waiting is not null) {
                var merged = descriptor.Merge!(descriptor.Deserialize(waiting.Command, json), command);
                var text = descriptor.Serialize(merged, json);
                var updated = await on.ExecuteAsync(
                        $"""
                         UPDATE {tables.Jobs}
                         SET command = {text}, due_on_utc = {row.DueOnUtc}, queue = {row.Queue}, role = {row.Role}, failures = 0,
                             losses = 0, error = NULL, trace_parent = {row.TraceParent}, enqueued_by = {row.EnqueuedBy},
                             {JobStatements.ClearProgressAndState}, {JobStatements.ClearPostponement}
                         WHERE id = {waiting.Id} AND state = {JobStates.Waiting}
                         """,
                        ct)
                    .ConfigureAwait(false);
                if (updated == 1) return new EnqueuedJob { Id = waiting.Id, Outcome = EnqueueOutcome.Merged };

                continue;
            }

            // Another enqueue may insert first; then its row is the waiting one, and the next round merges into it.
            var inserted = await on.QueryValueOrDefaultAsync<Guid?>(
                    $"""
                     {tables.Insert(row)}
                     {JobStatements.SingleWaitingConflict} DO NOTHING
                     RETURNING id
                     """,
                    ct)
                .ConfigureAwait(false);
            if (inserted is not null) return new EnqueuedJob { Id = row.Id, Outcome = EnqueueOutcome.Created };
        }

        throw new InvalidOperationException(
            $"The job '{row.Name}' could not be merged into its waiting job: concurrent enqueues kept changing it.");
    }

    // FR-048 for a cancel by key: counted under the job's current name and each job's queue, after the commit as
    // CountCancelledAsync.
    private void CountCancelled(JobStoreCall store, string name, IReadOnlyList<string> queues) {
        void Record() {
            foreach (var queue in queues)
                JobTelemetry.RecordWritten(name, queue, JobStates.Cancelled, failedAttempt: false);
        }

        if (store.Session.CurrentTransaction is null) {
            Record();
            return;
        }

        if (store.Services.GetService(typeof(IAfterCommit)) is AfterCommitWork afterCommit && afterCommit.OpenFrame is not null)
            afterCommit.Enqueue(_ => {
                Record();
                return ValueTask.CompletedTask;
            });
    }

    // A waiting job was cancelled: its client event (spec 0082, FR-028) and its count (FR-048), both from one read of the
    // row, made only when one of them is wanted.
    private async Task CancelledAsync(JobStoreCall store, Guid id, CancellationToken ct) {
        var changes = store.Services.GetService(typeof(JobChangeFeed)) is JobChangeFeed { IsActive: true };
        if (!changes && !JobTelemetry.Ended.Enabled && !ends.Any) return;

        if (await store.Tables.FindAsync(store.Session, id, ct).ConfigureAwait(false) is not { } row) return;

        if (changes) ChangedAfterCommit(store, JobChange.Of(row, store.Key));
        if (JobTelemetry.Ended.Enabled) CountCancelled(store, row);
        await ends.TellAsync(store.Services, row, row.State, null, null, ct).ConfigureAwait(false);
    }

    // FR-048: the end of a waiting job is counted once it committed: after the caller's commit, at once without a
    // transaction, and not at all in a transaction whose commit the store cannot follow, such as a test scope's.
    private void CountCancelled(JobStoreCall store, JobRow row) {
        var name = JobTelemetry.NameOf(catalog, row.Name);
        var queue = row.Queue;
        if (store.Session.CurrentTransaction is null) {
            JobTelemetry.RecordWritten(name, queue, JobStates.Cancelled, failedAttempt: false);
            return;
        }

        if (store.Services.GetService(typeof(IAfterCommit)) is AfterCommitWork afterCommit && afterCommit.OpenFrame is not null)
            afterCommit.Enqueue(_ => {
                JobTelemetry.RecordWritten(name, queue, JobStates.Cancelled, failedAttempt: false);
                return ValueTask.CompletedTask;
            });
    }

    // A job of an ordered key was enqueued, retried or cancelled: when the caller's transaction reads an old snapshot, the
    // worker looks for a first job that stayed blocked, once the transaction committed.
    private async ValueTask OrderChangedAsync(JobStoreCall store, CancellationToken ct) {
        if (store.Session.CurrentTransaction is not { } transaction) return;

        var provider = await JobStatements.ProviderOfAsync(store.Session, ct).ConfigureAwait(false);
        if (JobOrder.MayMiss(provider, transaction)
            && store.Services.GetService(typeof(ISqlSessionEnlistment)) is ISqlSessionEnlistment enlistment)
            ((JobsCommitted)store.Services.GetService(typeof(JobsCommitted))!).AddOrderMiss(enlistment);
    }

    /// <summary>
    /// Wakes this node's worker once the caller's transaction committed, or now outside one: a worker that is woken before
    /// the commit would not see the job.
    /// </summary>
    internal static void WakeAfterCommit(ISqlSession session, IServiceProvider services, JobWakeUp wakeUp) {
        if (session.CurrentTransaction is not null
            && services.GetService(typeof(IAfterCommit)) is AfterCommitWork afterCommit
            && afterCommit.OpenFrame is not null) {
            afterCommit.Enqueue(_ => {
                wakeUp.Signal();
                return ValueTask.CompletedTask;
            });
            return;
        }

        wakeUp.Signal();
    }

    // Spec 0082, FR-028: the client event of a change, once the caller's transaction committed, or now outside one.
    private static void ChangedAfterCommit(JobStoreCall store, JobChange change) {
        JobChangeFeed.AfterCommit(store.Session, store.Services, change);
    }

    // Spec 0073, FR-010: an enqueue that took effect wakes this node's worker once it committed, and, when that worker
    // cannot start the job, the workers of other nodes. Nothing is sent before the commit, nor after a rollback, nor in the
    // caller's transaction.
    private static void EnqueuedAfterCommit(JobStoreCall store, string queue, DateTimeOffset due, string? role) {
        EnqueuedAfterCommit(store.Session, store.Services, store.Key, queue, due, role);
    }

    /// <summary>
    /// The key of the store of the scope of <paramref name="services"/> as the worker keys it: the tenant of the store
    /// under a store per tenant, empty on one database.
    /// </summary>
    internal static string StoreKeyOf(IServiceProvider services) {
        return services.GetService(typeof(IStoreLoop)) is not null
               && services.GetService(typeof(ITenantContext)) is ITenantContext { TenantId: { } tenant }
            ? tenant
            : JobStores.OwnKey;
    }

    /// <summary>
    /// After the caller's transaction committed, or now outside one: wakes this node's worker for a job of
    /// <paramref name="queue"/> that waits until <paramref name="due"/> in the store of <paramref name="store"/>, and the
    /// workers of other nodes when this one cannot start it (<see cref="JobHints"/>).
    /// </summary>
    internal static void EnqueuedAfterCommit(ISqlSession session, IServiceProvider services, string store, string queue,
        DateTimeOffset due, string? role = null) {
        var hints = (JobHints)services.GetService(typeof(JobHints))!;
        if (session.CurrentTransaction is not null
            && services.GetService(typeof(ISqlSessionEnlistment)) is ISqlSessionEnlistment enlistment) {
            ((JobsCommitted)services.GetService(typeof(JobsCommitted))!).Add(enlistment, store, queue, due, role);
            return;
        }

        hints.Committed(store, queue, due, role);
    }
}
