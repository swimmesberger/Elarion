using System.Diagnostics;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Queues;
using Elarion.Abstractions.Serialization;
using Elarion.Sql;
using Elarion.StoredErrorJson;

namespace Elarion.Jobs;

/// <summary>
/// Writes to the record of a job what became of its message, in the transaction that ends the message or lets it wait again
/// (ADR-0275, point 12), and tells who wants to know: the package that enqueued it for a parent, the client events and the
/// metrics.
/// </summary>
internal sealed class JobEndings(JobCatalog catalog, JobParents parents, JobChangeFeed changes, IElarionJsonSerialization json, TimeProvider time) {
    /// <summary>The message of a job ended.</summary>
    /// <param name="services">The services of the scope whose transaction ends the message, in the job's tenant.</param>
    /// <param name="end">The end.</param>
    /// <param name="ct">Cancels the writes.</param>
    public async ValueTask EndedAsync(IServiceProvider services, MessageEnd end, CancellationToken ct) {
        await using var store = JobStores.OpenForRun(services);
        var stored = JobMessages.JobOf(end.Name);
        catalog.TryGetByName(stored, out var job);
        var state = JobStates.Of(end.Outcome);
        var error = JobErrors.Of(end.Error);
        if (end.Outcome == MessageOutcome.Superseded && job?.Merge is not null
            && await MergeIntoNewerAsync(store, job, end, ct).ConfigureAwait(false) is { } unmerged)
            (state, error) = (JobStates.Failed, unmerged);

        var call = end.Request as JobAttempt;
        // Its message is kept: the later jobs of its key wait until an operator retries or cancels this one.
        var holds = job is { InOrder: true, ContinueAfterFailure: false } && end.Outcome is MessageOutcome.Dead or MessageOutcome.WorkerLost;
        var postponed = end.Postponement;
        var update = new SqlStatement(
            $"""
             UPDATE {store.Tables.Jobs}
             SET state = {state}, name = {stored}, queue = {end.Queue}, attempts = attempts + {end.Attempts}, due_on_utc = {end.DueAt},
                 started_on_utc = {end.StartedAt}, ended_on_utc = {time.GetUtcNow()}, error = {(error is null ? null : StoredError.Write(error))},
                 holds_key = {holds}, postponed_count = {postponed?.Count}, postponed_ms = {(long?)postponed?.Total.TotalMilliseconds},
                 postponed_reason = {postponed?.Reason}{Reported(call)}
             WHERE id = {end.Id} AND (state = {JobStates.Open} OR holds_key)
             """);
        if (parents.Any || changes.IsActive) {
            var row = await store.Session.QueryFirstOrDefaultAsync<JobChangeRow>($"{update} RETURNING {JobChangeRow.Columns}", ct)
                .ConfigureAwait(false);
            if (row is null) return;

            var parent = JobRow.JobParentOf(row.ParentResource, row.ParentId);
            if (parents.Of(parent) is { } observer)
                await observer.EndedAsync(services, new JobEnd(row.Id, row.Name, parent!.Id, JobStates.Parse(state), error,
                    state == JobStates.Succeeded ? AnswerOf(job, call) : null), ct).ConfigureAwait(false);
            store.Changed(JobChange.Of(row, JobStates.Parse(state), store.Key));
        }
        else if (await store.Session.ExecuteAsync(update, ct).ConfigureAwait(false) == 0) {
            return;
        }

        Measure(store, end.Id, job?.Name ?? stored, end.Queue, state, call);
    }

    /// <summary>The message of a job waits again after an attempt that failed or postponed it.</summary>
    public async ValueTask WaitsAgainAsync(IServiceProvider services, MessageWait wait, CancellationToken ct) {
        await using var store = JobStores.OpenForRun(services);
        var call = wait.Request as JobAttempt;
        if (call?.Progress?.Unwritten is not null)
            await store.Session.ExecuteAsync(
                $"UPDATE {store.Tables.Jobs} SET queue = {wait.Queue}{Reported(call)} WHERE id = {wait.Id}", ct).ConfigureAwait(false);
        var stored = JobMessages.JobOf(wait.Name);
        if (changes.IsActive && await ReadAsync(store, wait.Id, ct).ConfigureAwait(false) is { } row)
            store.Changed(JobChange.Of(row, JobState.Waiting, store.Key) with {
                Attempts = row.Attempts + wait.Attempts, Postponed = wait.Postponed
            });
        Measure(store, wait.Id, catalog.TryGetByName(stored, out var job) ? job.Name : stored, wait.Queue,
            wait.Postponed ? JobTelemetry.Postponed : JobTelemetry.Retry, call);
    }

    public static Task<JobChangeRow?> ReadAsync(JobStoreCall store, Guid id, CancellationToken ct) {
        return store.Session.QueryFirstOrDefaultAsync<JobChangeRow>(
            $"SELECT {JobChangeRow.Columns} FROM {store.Tables.Jobs} WHERE id = {id}", ct);
    }

    private static void Measure(JobStoreCall store, Guid id, string name, string queue, string outcome, JobAttempt? call) {
        if (JobTelemetry.IsObserved)
            JobsCommitted.Measured(store.Session, store.Services,
                new JobMeasure(id, name, queue, outcome, call is null ? null : Stopwatch.GetElapsedTime(call.Started)));
    }

    // The report the throttle held back goes with the end of the attempt (spec 0082, FR-022).
    private static SqlStatement Reported(JobAttempt? call) {
        return call?.Progress?.Unwritten is { } progress
            ? new SqlStatement(
                $", progress_percent = {progress.Percent}, progress_text = {progress.Text}, progress_on_utc = {progress.ReportedAt}")
            : SqlStatement.Empty;
    }

    private string? AnswerOf(JobDescriptor? job, JobAttempt? call) {
        return call?.Run?.Answer is { } answer && job?.SerializeAnswer is { } serialize ? serialize(answer, json.Options) : null;
    }

    /// <summary>
    /// Merges the command of a job that would have waited again into the newer one of its key, which took its place
    /// (spec 0068, FR-033): the older command is the waiting one, the newer the next. The newer one keeps its due time.
    /// </summary>
    /// <returns>Why it could not be merged: the job then failed, and the newer one stays as it was.</returns>
    private async Task<AppError?> MergeIntoNewerAsync(JobStoreCall store, JobDescriptor job, MessageEnd end, CancellationToken ct) {
        if (await JobRecords.FindAsync(store, end.Id, null, ct).ConfigureAwait(false) is not { } older) return null;

        foreach (var (newer, _) in await JobRecords.WaitingAsync(store, job, older.JobKey, older.TenantId, ct).ConfigureAwait(false)) {
            if (newer.Id == end.Id) continue;

            AppError? unmerged = null;
            string? merged = null;
            await store.Queue.RewriteAsync(newer.Id, body => {
                (merged, unmerged) = Merge(job, older, newer.Id, body);
                return merged ?? body;
            }, ct).ConfigureAwait(false);
            if (merged is not null)
                await store.Session.ExecuteAsync(
                    $"UPDATE {store.Tables.Jobs} SET command = {merged} WHERE id = {newer.Id}", ct).ConfigureAwait(false);
            return unmerged;
        }

        return null;
    }

    private (string? Command, AppError? Error) Merge(JobDescriptor job, JobRow older, Guid newerId, string newer) {
        object waiting, next;
        try {
            waiting = job.Deserialize(older.Command, json.Options);
        }
        catch (Exception ex) {
            return (null, AppError.Internal($"This build cannot read the stored command: {UnreadablePayloadException.Of(ex, job.CommandType, json.Options).Message}", JobErrors.Unreadable));
        }

        try {
            next = job.Deserialize(newer, json.Options);
        }
        catch (Exception ex) {
            return (null, AppError.Internal(
                $"The command of the newer waiting job {newerId} cannot be read, so this one cannot be merged into it: "
                + UnreadablePayloadException.Of(ex, job.CommandType, json.Options).Message,
                JobErrors.Unreadable));
        }

        try {
            return (job.Serialize(job.Merge!(waiting, next), json.Options), null);
        }
        catch (Exception ex) {
            return (null, AppError.Internal(
                $"The command could not be merged into the newer waiting job {newerId}: {ex.GetType().FullName}: {ex.Message}",
                JobErrors.MergeFailed));
        }
    }
}
