using Elarion.Abstractions;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Serialization;
using Elarion.AmbientTenant;
using Elarion.Pipeline;
using Elarion.Sql;
using Elarion.Sql.Stores;
using EnqueueOutcome = Elarion.Abstractions.Jobs.EnqueueOutcome;
using MessageOutcome = Elarion.Abstractions.Queues.MessageOutcome;
using SentOutcome = Elarion.Abstractions.Queues.EnqueueOutcome;

namespace Elarion.Jobs;

/// <summary>
/// The application's <see cref="IJobs"/> on the queue (ADR-0221, ADR-0275): a job is a message, which waits, runs and is
/// retried, and a record with the same id, which holds the command and says how the job ended. An enqueue, a cancel and a
/// retry inside a unit of work run in its transaction and take effect when it commits; outside one each is stored when the
/// call returns.
/// </summary>
/// <remarks>
/// <para>
/// A change goes to the queue first, whose answer says what the record gets: a new job a record of its own, one that was
/// replaced or merged into the new command. So every writer locks the message before the record. The unique index of the
/// queue's waiting messages decides between two enqueues of one tenant, name and key.
/// </para>
/// <para>
/// An enqueue with a once-key (spec 0073) first inserts the key's rows into <c>elarion_job_once</c>, one per name of the
/// job, <c>ON CONFLICT DO NOTHING</c>; when one of them was there it answers that row's job and writes nothing else. On
/// PostgreSQL that is one statement, which reads the existing key in the same round trip; a key that a concurrent
/// enqueue committed while this one waited at the primary key is read by a second. When a rule gives another job than the
/// new one, a statement more points the keys at it.
/// </para>
/// <para>
/// A call in a tenant finds only jobs of that tenant's label (FR-051): a job of another tenant is neither read nor written.
/// A call without a label, in no tenant or in the system scope, sees every job.
/// </para>
/// <para>
/// A job of the application's own store (<see cref="JobDescriptor.OwnStore"/>, spec 0070) is stored without a label. Where
/// the host keeps stores apart it is written to that store, and the calls that read and change jobs work there in a scope
/// without a label (<see cref="JobStores"/>).
/// </para>
/// </remarks>
internal sealed class SqlJobs(
    JobCatalog catalog,
    IElarionJsonSerialization json,
    TimeProvider time,
    IServiceProvider services,
    JobEndings endings,
    JobParents parents) : IJobs, IJobStore {
    /// <summary>The longest name of a role, as the queue keeps it.</summary>
    internal const int MaxRoleLength = 200;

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

        if (options.Role is { } role && (string.IsNullOrWhiteSpace(role) || role.Length > MaxRoleLength))
            throw new ArgumentException(
                $"The role of a job is the name of a role lease, not blank and at most {MaxRoleLength} characters long; "
                + "leave JobOptions.Role null for a job every node may run.", nameof(options));

        var descriptor = catalog.For(typeof(TCommand));
        // Spec 0084, FR-003: before anything is stored, also the key of a once-key.
        var queue = DeclaredQueues.Choose(descriptor, options.Queue, nameof(options));
        var now = time.GetUtcNow();
        var due = options.DueAt?.ToUniversalTime() ?? now + (options.Delay ?? TimeSpan.Zero);
        var row = NewRow(descriptor, command, now, UserOf(services),
            // The run enters the tenant of the enqueue; one of the system scope or of no tenant names none (ADR-0190), and
            // a job of the application's own store none either, whoever enqueued it (spec 0070, FR-001).
            descriptor.OwnStore ? null : TenantLabel.Read(services)) with { Queue = queue, Role = options.Role };
        await using var store = await JobStores.OpenToWriteAsync(services, descriptor.OwnStore, ct, descriptor).ConfigureAwait(false);
        return await EnqueueAsync(store, descriptor, row, command, due, options.OnceKey, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public JobDescriptor? Find(Type commandType) {
        ArgumentNullException.ThrowIfNull(commandType);
        return catalog.TryFor(commandType, out var descriptor) ? descriptor : null;
    }

    /// <inheritdoc />
    public async ValueTask<EnqueuedJob> EnqueueAsync(object command, Guid id, JobParent parent, CancellationToken ct = default) {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(parent);
        var descriptor = catalog.For(command.GetType());
        var now = time.GetUtcNow();
        var row = NewRow(descriptor, command, now, null, descriptor.OwnStore ? null : TenantLabel.Read(services)) with {
            Id = id, ParentId = parent.Id, ParentResource = parent.Resource
        };
        await using var store = await JobStores.OpenToWriteAsync(services, descriptor.OwnStore, ct, descriptor).ConfigureAwait(false);
        return await EnqueueAsync(store, descriptor, row, command, now, null, ct).ConfigureAwait(false);
    }

    /// <summary>The record of a new job of <paramref name="descriptor"/>, in its queue.</summary>
    internal JobRow NewRow(JobDescriptor descriptor, object command, DateTimeOffset now, string? enqueuedBy, string? tenantId) {
        return new JobRow {
            Id = Guid.CreateVersion7(),
            Name = descriptor.Name,
            JobKey = descriptor.Key?.Invoke(command),
            Queue = descriptor.Queue,
            Command = descriptor.Serialize(command, json.Options),
            State = JobStates.Open,
            EnqueuedOnUtc = now,
            EnqueuedBy = enqueuedBy,
            TenantId = tenantId,
            TraceId = JobTraces.Current
        };
    }

    /// <summary>The user a job is enqueued by.</summary>
    internal static string? UserOf(IServiceProvider services) {
        return services.GetService(typeof(ICurrentUser)) is ICurrentUser { IsAuthenticated: true } user ? user.UserId : null;
    }

    /// <summary>
    /// Enqueues <paramref name="row"/> by its job's <c>WhenWaiting</c> rule: the enqueue of a caller, of a schedule and of a
    /// workflow's step alike.
    /// </summary>
    internal async ValueTask<EnqueuedJob> EnqueueAsync(JobStoreCall store, JobDescriptor descriptor, JobRow row, object command,
        DateTimeOffset due, string? onceKey, CancellationToken ct) {
        await using var unit = await store.BeginAsync(ct).ConfigureAwait(false);
        // In one order on every node, so two enqueues of a renamed job wait for each other at the first name, never in a
        // circle; an old node writes only the former name, and the two meet on it.
        string[] names = onceKey is null ? [] : [.. descriptor.Aliases.Prepend(descriptor.Name).Order(StringComparer.Ordinal)];
        if (onceKey is not null
            && await ClaimOnceKeyAsync(store.Session, store.Tables.Once, row.TenantId ?? "", names, onceKey, row.Id, ct)
                .ConfigureAwait(false) is { } first) {
            await unit.CommitAsync(ct).ConfigureAwait(false);
            return new EnqueuedJob { Id = first, Outcome = EnqueueOutcome.AlreadyEnqueued };
        }

        var message = JobMessages.Of(descriptor, row, due);
        var merged = row.Command;
        var sent = descriptor.Merge is { } merge
            ? await store.Queue.MergeAsync(message, waiting =>
                merged = descriptor.Serialize(merge(descriptor.Deserialize(waiting, json.Options), command), json.Options), ct).ConfigureAwait(false)
            : await store.Queue.EnqueueAsync(message, ct).ConfigureAwait(false);
        var outcome = sent.Outcome switch {
            SentOutcome.Added => EnqueueOutcome.Created,
            SentOutcome.Kept => EnqueueOutcome.Kept,
            SentOutcome.Replaced => EnqueueOutcome.Replaced,
            _ => EnqueueOutcome.Merged
        };
        switch (outcome) {
            case EnqueueOutcome.Created:
                await store.Session.ExecuteAsync(store.Tables.Insert(row), ct).ConfigureAwait(false);
                // Spec 0082, FR-028: a new job. One that was kept, replaced or merged into waited and still waits.
                store.Changed(JobChange.Waiting(row, store.Key));
                break;
            case EnqueueOutcome.Replaced or EnqueueOutcome.Merged:
                // A new command clears what the job that waited saved and reported for the old one (spec 0082).
                await store.Session.ExecuteAsync(
                        $"""
                         UPDATE {store.Tables.Jobs}
                         SET command = {merged}, name = {row.Name}, queue = {row.Queue}, role = {row.Role}, enqueued_by = {row.EnqueuedBy},
                             trace_id = {row.TraceId},
                             saved_state = NULL, progress_percent = NULL, progress_text = NULL, progress_on_utc = NULL
                         WHERE id = {sent.Id}
                         """, ct)
                    .ConfigureAwait(false);
                break;
        }

        // The keys point to the job that waited, not to the one never written.
        if (onceKey is not null && sent.Id != row.Id)
            await store.Session.ExecuteAsync(
                    $"""
                     UPDATE {store.Tables.Once} SET job_id = {sent.Id}
                     WHERE tenant_id = {row.TenantId ?? ""} AND name IN {names} AND once_key = {onceKey} AND job_id = {row.Id}
                     """, ct)
                .ConfigureAwait(false);
        await unit.CommitAsync(ct).ConfigureAwait(false);
        return new EnqueuedJob { Id = sent.Id, Outcome = outcome };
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
        if (StoreDatabase.PostgreSqlOrSqlite(await on.GetConnectionAsync(ct).ConfigureAwait(false), Migrations.JobsMigrations.StoreName)
            == StoreProvider.PostgreSql) {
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

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<JobInfo>> FindAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default) {
        ArgumentNullException.ThrowIfNull(ids);
        if (ids.Count == 0) return [];

        await using var store = JobStores.OpenForCaller(services);
        var rows = await store.Session.QueryAsync<JobRow>(
                $"""
                 SELECT {JobTables.Columns} FROM {store.Tables.Jobs}
                 WHERE id IN {ids}{TenantLabel.Matches(TenantLabel.Read(services))}
                 """, ct)
            .ConfigureAwait(false);
        return await JobRecords.DescribeAsync(store, catalog, rows, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<int> DeleteEndedAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default) {
        ArgumentNullException.ThrowIfNull(ids);
        if (ids.Count == 0) return 0;

        await using var store = JobStores.OpenForCaller(services);
        return await store.Session.ExecuteAsync(
                $"""
                 DELETE FROM {store.Tables.Jobs}
                 WHERE id IN {ids} AND state <> {JobStates.Open} AND NOT holds_key{TenantLabel.Matches(TenantLabel.Read(services))}
                 """,
                ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<JobInfo?> GetAsync(Guid id, CancellationToken ct = default) {
        await using var store = JobStores.OpenForCaller(services);
        return await JobRecords.FindAsync(store, id, TenantLabel.Read(services), ct).ConfigureAwait(false) is { } row
            ? (await JobRecords.DescribeAsync(store, catalog, [row], ct).ConfigureAwait(false))[0]
            : null;
    }

    /// <inheritdoc />
    public async ValueTask<JobCancelOutcome> CancelAsync(Guid id, CancellationToken ct = default) {
        await using var store = JobStores.OpenForCaller(services);
        if (await JobRecords.FindAsync(store, id, TenantLabel.Read(services), ct).ConfigureAwait(false) is not { } row)
            return JobCancelOutcome.NotFound;
        // Also a failed or interrupted job that holds its place in an ordered key: skipped, so the next one goes on.
        if (!row.IsOpen && !row.HoldsKey) return JobCancelOutcome.AlreadyEnded;

        await TenantLabel.SaveCallersRowsAsync(store.Services, ct).ConfigureAwait(false);
        await using var unit = await store.BeginAsync(ct).ConfigureAwait(false);
        var change = await store.Queue.CancelAsync(id, ct).ConfigureAwait(false);
        // The queue tells the end of a message to its consumer, and a job this build does not know has none.
        if (change == MessageChange.Made && !catalog.TryGetByName(row.Name, out _)) {
            using var tenant = TenantLabel.Enter(store.Services, row.TenantId);
            await endings.EndedAsync(store.Services, new MessageEnd {
                Id = id, Name = JobMessages.NameOf(row.Name), Queue = row.Queue, Outcome = MessageOutcome.Cancelled, Attempts = 0,
                DueAt = row.DueOnUtc ?? row.EnqueuedOnUtc, StartedAt = row.StartedOnUtc
            }, ct).ConfigureAwait(false);
        }

        await unit.CommitAsync(ct).ConfigureAwait(false);
        return change switch {
            MessageChange.Made => JobCancelOutcome.Cancelled,
            MessageChange.Requested => JobCancelOutcome.StopRequested,
            _ => JobCancelOutcome.AlreadyEnded
        };
    }

    /// <inheritdoc />
    public async ValueTask<JobRetryOutcome> RetryAsync(Guid id, CancellationToken ct = default) {
        await using var store = JobStores.OpenForCaller(services);
        var label = TenantLabel.Read(services);
        await TenantLabel.SaveCallersRowsAsync(store.Services, ct).ConfigureAwait(false);
        await using var unit = await store.BeginAsync(ct).ConfigureAwait(false);
        if (await JobRecords.FindAsync(store, id, label, ct).ConfigureAwait(false) is not { } row) return JobRetryOutcome.NotFound;
        if (!IsRetryable(row)) return JobRetryOutcome.NotRetryable;

        // The job waits in its own tenant, whoever retries it.
        using var tenant = TenantLabel.Enter(store.Services, row.TenantId);
        // What the job ran for has its answer, and would not learn of another (spec 0165, FR-021).
        var parent = JobRow.JobParentOf(row.ParentResource, row.ParentId);
        if (parents.Of(parent) is { } observer
            && await observer.HasRecordedAsync(store.Services, parent!.Id, id, ct).ConfigureAwait(false))
            return JobRetryOutcome.RecordedByParent;

        catalog.TryGetByName(row.Name, out var job);
        var now = time.GetUtcNow();
        if (row.HoldsKey) {
            // Its message still holds the place in the order of its key.
            if (await store.Queue.RetryAsync(id, ct).ConfigureAwait(false) != MessageChange.Made) return JobRetryOutcome.NotRetryable;
        }
        else {
            var provider = StoreDatabase.PostgreSqlOrSqlite(await store.Session.GetConnectionAsync(ct).ConfigureAwait(false),
                Migrations.JobsMigrations.StoreName);
            // No message: the record decides between two retries.
            var locked = provider == StoreProvider.PostgreSql ? SqlStatement.Verbatim(" FOR UPDATE") : SqlStatement.Empty;
            if (await JobRecords.FindAsync(store, id, null, ct, locked).ConfigureAwait(false) is not { } current || !IsRetryable(current))
                return JobRetryOutcome.NotRetryable;

            // Under its current name, by which an enqueue of the same key finds it, and in a queue the job still declares.
            row = job is null
                ? current
                : current with { Name = job.Name, Queue = DeclaredQueues.Of(job).Contains(current.Queue) ? current.Queue : job.Queue };
            if (job is not null && job.WhenWaiting != WhenWaiting.Add
                && (await JobRecords.WaitingAsync(store, job, row.JobKey, row.TenantId, ct).ConfigureAwait(false)).Count > 0)
                return JobRetryOutcome.NewerWaits;

            var message = JobMessages.Of(job, row, now);
            // One that was enqueued since the check stays, whatever the job's rule.
            if (message.OneWaiting != OneWaiting.No) message = message with { OneWaiting = OneWaiting.Keep };
            if ((await store.Queue.EnqueueAsync(message, ct).ConfigureAwait(false)).Outcome != SentOutcome.Added)
                return JobRetryOutcome.NewerWaits;
        }

        await store.Session.ExecuteAsync(
                $"""
                 UPDATE {store.Tables.Jobs}
                 SET state = {JobStates.Open}, name = {row.Name}, queue = {row.Queue}, ended_on_utc = NULL, error = NULL, holds_key = {false},
                     postponed_count = NULL, postponed_ms = NULL, postponed_reason = NULL
                 WHERE id = {id}
                 """, ct)
            .ConfigureAwait(false);
        store.Changed(JobChange.Waiting(row, store.Key));
        await unit.CommitAsync(ct).ConfigureAwait(false);
        return JobRetryOutcome.Waiting;

        static bool IsRetryable(JobRow row) {
            return row.State is JobStates.Failed or JobStates.Interrupted or JobStates.Cancelled;
        }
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

    // FR-006: a plain read, so it never waits for a command that holds the job.
    private async ValueTask<JobInfo?> FindWaitingAsync((JobDescriptor Descriptor, string Key) waiting, CancellationToken ct) {
        await using var store = JobStores.OpenForCaller(services);
        var found = await JobRecords.WaitingAsync(store, waiting.Descriptor, waiting.Key, TenantLabel.Read(services), ct).ConfigureAwait(false);
        return found.Count == 0 ? null : found[0].Row.ToInfo(catalog, found[0].Message);
    }

    // FR-007. Every waiting job of the key is cancelled: there is one, or, while an old and a new node enqueued at once
    // across a rename, one per stored name.
    private async ValueTask<CancelWaitingOutcome> CancelWaitingAsync((JobDescriptor Descriptor, string Key) waiting,
        CancellationToken ct) {
        var tenant = TenantLabel.Read(services);
        await using var store = JobStores.OpenForCaller(services);
        await TenantLabel.SaveCallersRowsAsync(store.Services, ct).ConfigureAwait(false);
        await using var unit = await store.BeginAsync(ct).ConfigureAwait(false);
        var cancelled = false;
        foreach (var (row, _) in await JobRecords.WaitingAsync(store, waiting.Descriptor, waiting.Key, tenant, ct).ConfigureAwait(false))
            cancelled |= await store.Queue.CancelWaitingAsync(row.Id, ct).ConfigureAwait(false) == MessageChange.Made;
        await unit.CommitAsync(ct).ConfigureAwait(false);
        if (cancelled) return CancelWaitingOutcome.Cancelled;

        // Nothing waited, or it started meanwhile: a second look tells a job that runs from none.
        var messages = await store.Queue.FindAsync(JobMessages.NameOf(waiting.Descriptor.Name), JobMessages.KeyOf(waiting.Key)!, ct)
            .ConfigureAwait(false);
        Guid[] running = [.. messages.Where(static message => message.State == MessageState.Running).Select(static message => message.Id)];
        return running.Length > 0 && await store.Session.QueryValueAsync<bool>(
                $"SELECT EXISTS (SELECT 1 FROM {store.Tables.Jobs} WHERE id IN {running} AND coalesce(tenant_id, '') = {tenant ?? ""})", ct)
            .ConfigureAwait(false)
            ? CancelWaitingOutcome.Running
            : CancelWaitingOutcome.NotFound;
    }
}
