using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Elarion.Abstractions;
using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.Pipeline;
using Elarion.Pipeline;
using Elarion.Sql;
using Elarion.Sql.Stores;

namespace Elarion.Jobs;

/// <summary>
/// The statements of the job store, written once for PostgreSQL and SQLite (ADR-0145) where both run them, and per
/// database where they differ: the claim's lock, row locks, and the lease clock.
/// </summary>
/// <remarks>
/// Leases use the database's clock on PostgreSQL (<c>clock_timestamp()</c>), so a clock difference between nodes does not
/// matter, and the machine's on SQLite, whose file only processes of one machine share. Due times come from the
/// application's <see cref="TimeProvider"/>, so tests move them.
/// </remarks>
internal static class JobStatements {
    /// <summary>The text of the claim's advisory lock: the framework scope <c>elarion.jobs.claim</c>.</summary>
    public static readonly string ClaimLockText = AdvisoryLockKey.FrameworkText("elarion.jobs.claim", "");

    [SuppressMessage("Elarion.Sql", "ELSQL042", Justification = "The generated column list.")]
    public static readonly SqlStatement Columns = SqlStatement.Verbatim(JobRowSqlMapper.Columns.All);

    /// <summary>The lease clock, moved by <paramref name="offset"/>.</summary>
    public static SqlStatement LeaseClock(StoreProvider provider, TimeSpan offset) {
        return provider == StoreProvider.PostgreSql
            ? new SqlStatement($"clock_timestamp() + make_interval(secs => {offset.TotalSeconds})")
            : new SqlStatement($"{DateTimeOffset.UtcNow + offset}");
    }

    /// <summary><c>FOR UPDATE</c> on PostgreSQL; nothing on SQLite, whose write transaction already excludes every writer.</summary>
    public static SqlStatement ForUpdate(StoreProvider provider, bool skipLocked = false) {
        if (provider != StoreProvider.PostgreSql) return SqlStatement.Empty;

        return skipLocked ? SqlStatement.Verbatim(" FOR UPDATE SKIP LOCKED") : SqlStatement.Verbatim(" FOR UPDATE");
    }

    /// <summary><c>FOR SHARE</c> on PostgreSQL; nothing on SQLite, whose write transaction already excludes every writer.</summary>
    public static SqlStatement ForShare(StoreProvider provider) {
        return provider == StoreProvider.PostgreSql ? SqlStatement.Verbatim(" FOR SHARE") : SqlStatement.Empty;
    }

    /// <summary>
    /// The due time of a job that waits for another job to end (spec 0083, FR-012): later than any clock reaches, so no
    /// claim takes it, until the end of the other job sets its due time to that end (<c>tr_elarion_jobs_wake_parent</c>).
    /// </summary>
    public static readonly DateTimeOffset NotDue = new(9999, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>The database of <paramref name="connection"/>.</summary>
    public static StoreProvider ProviderOf(DbConnection connection) {
        return StoreDatabase.PostgreSqlOrSqlite(connection, Migrations.JobsMigrations.StoreName);
    }

    /// <summary>The database of the session's connection.</summary>
    public static async ValueTask<StoreProvider> ProviderOfAsync(ISqlStatementSession session, CancellationToken ct) {
        return ProviderOf(await session.GetConnectionAsync(ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Whether <paramref name="exception"/> is a unique violation: PostgreSQL's 23505, SQLite's <c>UNIQUE constraint
    /// failed</c>, which it reports for a unique index (<c>SQLITE_CONSTRAINT_UNIQUE</c>), a primary key
    /// (<c>_PRIMARYKEY</c>) and a rowid (<c>_ROWID</c>) alike; never another constraint error.
    /// </summary>
    /// <remarks>
    /// By SQLite's own text, as the SQL tier reads it (<see cref="SqlUniqueStatements"/>): Microsoft.Data.Sqlite keeps
    /// SQLite's code in a property of its own exception type, which this package does not reference, and fills neither
    /// <see cref="DbException.SqlState"/> nor <c>DbException.ErrorCode</c> with it (the latter is <c>E_FAIL</c>).
    /// </remarks>
    public static bool IsUniqueViolation(Exception exception) {
        return exception is DbException { SqlState: "23505" }
               || (exception is DbException sqlite && IsSqlite(sqlite)
                   && sqlite.Message.Contains("UNIQUE constraint failed", StringComparison.Ordinal));
    }

    /// <summary>
    /// Whether <paramref name="exception"/> is SQLite's busy or locked database, which no other writer gets past either:
    /// <c>SQLITE_BUSY</c> or <c>SQLITE_LOCKED</c> with any extended code, as the SQLite package's
    /// <see cref="IConcurrencyFailureClassifier"/> reads it from the driver's exception (lock not available).
    /// </summary>
    /// <remarks>
    /// The classifier, registered with SQLite (<c>AddElarionSqlite</c>), reads the driver's own code; this package takes
    /// no driver dependency. PostgreSQL's lock timeout, also a lock not available, is not meant: only a SQLite
    /// exception is asked about.
    /// </remarks>
    /// <param name="exception">The exception a statement of the job store threw.</param>
    /// <param name="classifiers">The application's concurrency failure classifiers.</param>
    public static bool IsSqliteBusy(Exception exception, IConcurrencyFailureClassifier[] classifiers) {
        return exception is DbException sqlite && IsSqlite(sqlite)
               && UnitOfWorkFailureAnswers.Classify(exception, classifiers) == ConcurrencyFailureKind.LockNotAvailable;
    }

    /// <summary>Whether <paramref name="exception"/> is PostgreSQL's <c>lock_timeout</c> (55P03): a wait for a lock ran out.</summary>
    public static bool IsLockTimeout(Exception exception) {
        return exception is DbException { SqlState: "55P03" };
    }

    /// <summary>
    /// Whether <paramref name="exception"/> says that a table or a column is not there: PostgreSQL's 42P01 or 42703,
    /// SQLite's "no such table" or "no such column". A store whose migrations have not run, or not all of them.
    /// </summary>
    public static bool IsMissingTableOrColumn(Exception exception) {
        return exception is DbException { SqlState: "42P01" or "42703" }
               // By SQLite's own text, as IsUniqueViolation reads it: the driver's ErrorCode is not SQLite's code.
               || (exception is DbException sqlite && IsSqlite(sqlite)
                   && (sqlite.Message.Contains("no such table", StringComparison.Ordinal)
                       || sqlite.Message.Contains("no such column", StringComparison.Ordinal)));
    }

    private static bool IsSqlite(DbException exception) {
        // By namespace, as the stores detect their providers: the package takes no driver dependency.
        return exception.GetType().FullName?.StartsWith("Microsoft.Data.Sqlite.", StringComparison.Ordinal) == true;
    }

    /// <summary>
    /// Runs <paramref name="write"/> under a savepoint of the session's open transaction, so a unique violation (a newer
    /// job that waits under a <c>WhenWaiting</c> rule) leaves the transaction usable: <see langword="false"/> then.
    /// Outside a transaction the statement fails alone.
    /// </summary>
    public static async ValueTask<bool> TryUniqueAsync(
        ISqlStatementSession session, Func<CancellationToken, Task> write, CancellationToken ct) {
        if (session.CurrentTransaction is not { } transaction) {
            try {
                await write(ct).ConfigureAwait(false);
                return true;
            }
            catch (Exception ex) when (IsUniqueViolation(ex)) {
                return false;
            }
        }

        const string savepoint = "elarion_jobs_unique";
        await transaction.SaveAsync(savepoint, ct).ConfigureAwait(false);
        try {
            await write(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsUniqueViolation(ex)) {
            await transaction.RollbackAsync(savepoint, CancellationToken.None).ConfigureAwait(false);
            return false;
        }

        await transaction.ReleaseAsync(savepoint, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// The waiting job of <paramref name="tenantId"/>, one of <paramref name="names"/> and <paramref name="key"/> under a
    /// <c>WhenWaiting</c> rule, other than <paramref name="except"/>. The rule holds per tenant: a job of one tenant is
    /// never kept for, replaced by or merged into one of another (FR-014). The names are a job's current name and its
    /// former ones (<see cref="NamesOf"/>), so a job that waits under the name it had before a rename is found too.
    /// </summary>
    public static async Task<JobRow?> SingleWaitingAsync(
        ISqlStatementSession session, StoreProvider provider, JobTables tables, string? tenantId,
        IReadOnlyCollection<string> names, string? key, Guid? except, CancellationToken ct) {
        var tenantText = tenantId ?? "";
        var keyText = key ?? "";
        var other = except is { } id ? new SqlStatement($" AND id <> {id}") : SqlStatement.Empty;
        return await session.QueryFirstOrDefaultAsync<JobRow>(
                $"""
                 SELECT {Columns} FROM {tables.Jobs}
                 WHERE coalesce(tenant_id, '') = {tenantText} AND name IN {names} AND coalesce(job_key, '') = {keyText}
                   AND state = {JobStates.Waiting} AND single_waiting = {true}{other}{ForUpdate(provider)}
                 """,
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// The names a job of <paramref name="descriptor"/> is stored under: its current name and its former ones; only
    /// <paramref name="stored"/> for a job this application does not know.
    /// </summary>
    public static IReadOnlyCollection<string> NamesOf(Abstractions.Jobs.JobDescriptor? descriptor, string stored) {
        if (descriptor is null) return [stored];

        return descriptor.Aliases.Count == 0 ? [descriptor.Name] : [descriptor.Name, .. descriptor.Aliases];
    }

    /// <summary>
    /// The condition of the unique index of waiting rows, written as the index declares it, so both databases see that the
    /// index serves a statement that names it.
    /// </summary>
    public static readonly SqlStatement WaitingSingle = SqlStatement.Verbatim("state = 'waiting' AND single_waiting");

    /// <summary>
    /// The conflict target of the unique index of waiting rows, for <c>INSERT … ON CONFLICT</c>: tenant, name and key.
    /// </summary>
    public static readonly SqlStatement SingleWaitingConflict = SqlStatement.Verbatim(
        "ON CONFLICT (coalesce(tenant_id, ''), name, coalesce(job_key, '')) WHERE state = 'waiting' AND single_waiting");

    /// <summary>
    /// Ends a running job, or lets it wait again under <paramref name="waitsAs"/>, guarded by its id, its worker and its
    /// attempt (the fence): no row means another worker took the job over, and nothing changes. A progress report the
    /// throttle held back (<paramref name="progress"/>, spec 0082) is written in the same statement.
    /// </summary>
    public static async Task<bool> EndAsync(
        ISqlStatementSession session, JobTables tables, JobRow job, Guid workerId, JobNext next, string waitsAs,
        DateTimeOffset now, CancellationToken ct, JobProgressValue? progress = null) {
        var error = next.Error is { } e ? JobErrorText.Write(e) : job.Error;
        var reported = ProgressSet(progress);
        var updated = next.Waits
            ? await session.ExecuteAsync(
                    $"""
                     UPDATE {tables.Jobs}
                     SET state = {JobStates.Waiting}, due_on_utc = {next.DueAt!.Value}, failures = {next.Failures},
                         losses = {next.Losses}, error = {error}, worker_id = NULL, cancel_requested = {false},
                         name = {waitsAs}{PostponedSet(next.Postponed)}{reported}
                     WHERE id = {job.Id} AND worker_id = {workerId} AND attempt = {job.Attempt}
                       AND state = {JobStates.Running}
                     """,
                    ct)
                .ConfigureAwait(false)
            : await session.ExecuteAsync(
                    $"""
                     UPDATE {tables.Jobs}
                     SET state = {next.State}, failures = {next.Failures}, losses = {next.Losses}, error = {error},
                         ended_on_utc = {now}{reported}{AnswerSet(next.Answer)}
                     WHERE id = {job.Id} AND worker_id = {workerId} AND attempt = {job.Attempt}
                       AND state = {JobStates.Running}
                     """,
                    ct)
                .ConfigureAwait(false);
        return updated == 1;
    }

    /// <summary>
    /// Marks a running job succeeded, guarded by the fence, with the progress report the throttle held back (spec 0082).
    /// </summary>
    public static async Task<bool> SucceedAsync(
        ISqlStatementSession session, JobTables tables, Guid id, Guid workerId, int attempt, DateTimeOffset now,
        CancellationToken ct, JobProgressValue? progress = null, string? answer = null) {
        return await session.ExecuteAsync(
                   $"""
                    UPDATE {tables.Jobs}
                    SET state = {JobStates.Succeeded}, ended_on_utc = {now}{ProgressSet(progress)}{AnswerSet(answer)}
                    WHERE id = {id} AND worker_id = {workerId} AND attempt = {attempt} AND state = {JobStates.Running}
                    """,
                   ct)
               .ConfigureAwait(false) == 1;
    }

    /// <summary>
    /// The answer a job that is a workflow step keeps for its run (spec 0083, FR-012), as more of a <c>SET</c>; nothing
    /// without one, so the statement of every other job is unchanged.
    /// </summary>
    public static SqlStatement AnswerSet(string? answer) {
        return answer is null ? SqlStatement.Empty : new SqlStatement($", answer = {answer}");
    }

    /// <summary>
    /// The columns of a postponement (spec 0092), as more of a <c>SET</c>; nothing without one, so any other end keeps what
    /// the job was postponed before.
    /// </summary>
    public static SqlStatement PostponedSet(JobPostponed? postponed) {
        return postponed is { } p
            ? new SqlStatement(
                $", postponed = {true}, postponed_count = {p.Count}, postponed_ms = {(long)p.Total.TotalMilliseconds}, postponed_reason = {p.Reason}")
            : SqlStatement.Empty;
    }

    /// <summary>
    /// What gives a job a fresh number of attempts gives it a fresh postponed time too (spec 0092, FR-011): a retry by an
    /// operator, and a new command under <c>Replace</c> or <c>Merge</c>.
    /// </summary>
    public static readonly SqlStatement ClearPostponement = SqlStatement.Verbatim(ClearPostponementText);

    /// <summary>The text of <see cref="ClearPostponement"/>, for a longer constant one.</summary>
    public const string ClearPostponementText =
        "postponed = false, postponed_count = 0, postponed_ms = 0, postponed_reason = NULL";

    /// <summary>
    /// Holds <paramref name="queue"/> until <paramref name="hold"/> ends (spec 0092, FR-013), in the open transaction that
    /// ends the attempt; a queue that is held longer already stays as it is (FR-015).
    /// </summary>
    public static async Task HoldQueueAsync(ISqlStatementSession session, JobTables tables, string queue, JobQueueHold hold,
        CancellationToken ct) {
        await session.ExecuteAsync(
                $"""
                 INSERT INTO {tables.QueueHolds} (queue, held_until, reason) VALUES ({queue}, {hold.Until}, {hold.Reason})
                 ON CONFLICT (queue) DO UPDATE SET held_until = excluded.held_until, reason = excluded.reason
                 WHERE excluded.held_until > {tables.QueueHolds}.held_until
                 """,
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Waits for the claim's lock on PostgreSQL and keeps it until the transaction ends, so what the transaction writes
    /// commits between two claims; nothing on SQLite, whose one write lock the claim holds as well. After it the
    /// transaction must not wait for one of the application's, since every claim would wait with it. Rows of jobs the
    /// transaction has written already are no deadlock: a claim skips a locked row or waits a few milliseconds for it.
    /// </summary>
    public static async Task TakeClaimLockAsync(ISqlStatementSession session, StoreProvider provider, JobTables tables,
        CancellationToken ct) {
        if (provider == StoreProvider.PostgreSql)
            await session.ExecuteAsync($"SELECT pg_advisory_xact_lock(hashtextextended({tables.ClaimLock}, 0))", ct)
                .ConfigureAwait(false);
    }

    /// <summary>The columns of a progress report, as more of a <c>SET</c>; nothing without one.</summary>
    public static SqlStatement ProgressSet(JobProgressValue? progress) {
        return progress is { } p
            ? new SqlStatement(
                $", progress_percent = {p.Percent}, progress_text = {p.Text}, progress_on_utc = {p.ReportedAt}")
            : SqlStatement.Empty;
    }

    /// <summary>
    /// What a new command under <c>Replace</c> or <c>Merge</c> clears of the job that waits (spec 0082): the saved state,
    /// which belongs to the old command, and the progress, which was the old command's.
    /// </summary>
    public static readonly SqlStatement ClearProgressAndState = SqlStatement.Verbatim(
        "saved_state = NULL, progress_percent = NULL, progress_text = NULL, progress_on_utc = NULL");
}

/// <summary>A progress report of a run (spec 0082, FR-022): the percentage, the text and the time of the report.</summary>
internal sealed record JobProgressValue(int? Percent, string? Text, DateTimeOffset ReportedAt);

/// <summary>The rule of a job that would wait again (FR-032): superseded when a newer one waits under its <c>WhenWaiting</c>.</summary>
internal static class JobRules {
    /// <summary>
    /// Writes <paramref name="next"/> for a running <paramref name="job"/>, guarded by the fence. A job under
    /// <c>Keep</c>, <c>Replace</c> or <c>Merge</c> that would wait again while a newer one of its tenant, name and key
    /// waits ends as superseded instead, and under <c>Merge</c> its command is first merged into the newer one: the older
    /// command is the waiting one, the newer the next. The merge is made before the first write, so a command that
    /// cannot be read or merged leaves no half state: the job then ends as failed with an error that says why, and the
    /// newer job stays as it is. The unique index on waiting rows decides a race with an enqueue: the write that loses
    /// ends the job as superseded. Runs in an open transaction.
    /// </summary>
    /// <remarks>
    /// The newer job is looked for under the job's current name and its former ones, whichever of them the job itself is
    /// stored under (FR-014, FR-032). A job of such a rule that waits again takes its current name: the unique index
    /// covers one stored name, and with the current name it decides between this write and an enqueue of a node that
    /// knows the same name, which inserts under it. Kept under a former name, the job and that enqueue would both wait. A
    /// node of the former version then leaves the job alone (FR-020), as it leaves every job enqueued under the new name.
    /// </remarks>
    /// <returns>
    /// The state the job was given, which the rules may have changed to superseded or failed; <see langword="null"/>
    /// when the fence matched no row: the job was taken over.
    /// </returns>
    public static async Task<string?> EndAsync(
        ISqlStatementSession session,
        StoreProvider provider,
        JobTables tables,
        JobRow job,
        Guid workerId,
        JobNext next,
        Abstractions.Jobs.JobDescriptor? descriptor,
        System.Text.Json.JsonSerializerOptions json,
        DateTimeOffset now,
        CancellationToken ct,
        JobProgressValue? progress = null) {
        if (!next.Waits || !job.SingleWaiting)
            return await WriteAsync(session, tables, job, workerId, next, job.Name, now, ct, progress).ConfigureAwait(false);

        var names = JobStatements.NamesOf(descriptor, job.Name);
        var current = descriptor?.Name ?? job.Name;
        for (var round = 0; round < 3; round++) {
            var newer = await JobStatements.SingleWaitingAsync(session, provider, tables, job.TenantId, names, job.JobKey,
                    job.Id, ct)
                .ConfigureAwait(false);
            if (newer is not null) {
                string? command = null;
                if (descriptor?.Merge is { } merge) {
                    var (merged, error) = TryMerge(descriptor, merge, job, newer, json);
                    if (error is not null) {
                        // FR-033: a job that cannot be merged ends alone; the newer one and every other job go on.
                        return await WriteAsync(session, tables, job, workerId, new JobNext {
                                State = JobStates.Failed, Failures = Math.Max(next.Failures, job.Failures + 1),
                                Losses = next.Losses, Error = error
                            }, job.Name, now, ct, progress)
                            .ConfigureAwait(false);
                    }

                    command = merged;
                }

                // The fenced end first: a run that was taken over must not change the newer job either (FR-034).
                if (await WriteAsync(session, tables, job, workerId, next with { State = JobStates.Superseded }, job.Name,
                            now, ct, progress)
                        .ConfigureAwait(false) is null)
                    return null;

                if (command is not null)
                    await session.ExecuteAsync(
                            $"UPDATE {tables.Jobs} SET command = {command} WHERE id = {newer.Id} AND state = {JobStates.Waiting}",
                            ct)
                        .ConfigureAwait(false);

                return JobStates.Superseded;
            }

            string? written = null;
            if (await JobStatements.TryUniqueAsync(session,
                    async token => written = await WriteAsync(session, tables, job, workerId, next, current, now, token,
                            progress)
                        .ConfigureAwait(false),
                    ct).ConfigureAwait(false))
                return written;
        }

        return await WriteAsync(session, tables, job, workerId, next with { State = JobStates.Superseded }, job.Name, now,
                ct, progress)
            .ConfigureAwait(false);
    }

    private static async Task<string?> WriteAsync(
        ISqlStatementSession session, JobTables tables, JobRow job, Guid workerId, JobNext next, string waitsAs,
        DateTimeOffset now, CancellationToken ct, JobProgressValue? progress) {
        return await JobStatements.EndAsync(session, tables, job, workerId, next, waitsAs, now, ct, progress)
                   .ConfigureAwait(false)
            ? next.State
            : null;
    }

    // The merged command, or the error that says why there is none: a stored command that cannot be read
    // (job.unreadable), or a merge of the application's that threw (job.merge_failed).
    private static (string? Command, AppError? Error) TryMerge(
        Abstractions.Jobs.JobDescriptor descriptor, Func<object, object, object> merge, JobRow job, JobRow newer,
        System.Text.Json.JsonSerializerOptions json) {
        object waiting, next;
        try {
            waiting = descriptor.Deserialize(job.Command, json);
        }
        catch (Exception ex) {
            return (null, AppError.Internal($"The stored command cannot be read: {ex.Message}", "job.unreadable"));
        }

        try {
            next = descriptor.Deserialize(newer.Command, json);
        }
        catch (Exception ex) {
            return (null, AppError.Internal(
                $"The command of the newer waiting job {newer.Id} cannot be read, so this one cannot be merged into it: "
                + ex.Message, "job.unreadable"));
        }

        try {
            return (descriptor.Serialize(merge(waiting, next), json), null);
        }
        catch (Exception ex) {
            return (null, AppError.Internal(
                $"The command could not be merged into the newer waiting job {newer.Id}: {ex.GetType().FullName}: "
                + ex.Message, "job.merge_failed"));
        }
    }
}
