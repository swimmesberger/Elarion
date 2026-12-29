using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using Elarion.Abstractions;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Paging;
using Elarion.Abstractions.Pipeline;
using Elarion.Paging;

namespace Elarion.Jobs.Operations;

/// <summary>Lists the jobs that match a filter, newest first, a page at a time.</summary>
public sealed record ListJobs : IQuery, IKeysetPageRequest {
    /// <summary>Which jobs; <see langword="null"/> for every job the caller sees.</summary>
    [Description("Which jobs; leave it out for every job.")]
    public JobFilter? Filter { get; init; }

    /// <inheritdoc />
    [Description("The endCursor of the page before, to read the page after it.")]
    public string? After { get; init; }

    /// <inheritdoc />
    [Description("The startCursor of the page after, to read the page before it.")]
    public string? Before { get; init; }

    /// <summary>How many jobs a page holds: 20 unless set, at most <see cref="JobsModule.MaxPageSize"/>.</summary>
    [Description("How many jobs a page holds: 20 unless set, at most 100.")]
    public int Size { get; init; } = 20;
}

/// <summary>
/// A page of jobs as <c>jobs.list</c> answers it, newest first: the shape of <see cref="Page{T}"/>, as a type of its own
/// so the module's generated JSON metadata describes it (it describes no generic type).
/// </summary>
public sealed record JobPage {
    /// <summary>The jobs of the page, newest first, without their stored commands.</summary>
    public required IReadOnlyList<JobInfo> Items { get; init; }

    /// <summary>The cursor of the page's first job: send it as <see cref="ListJobs.Before"/> for the page before.</summary>
    public string? StartCursor { get; init; }

    /// <summary>The cursor of the page's last job: send it as <see cref="ListJobs.After"/> for the page after.</summary>
    public string? EndCursor { get; init; }

    /// <summary>Whether older jobs follow this page.</summary>
    public bool HasNext { get; init; }

    /// <summary>Whether newer jobs precede this page.</summary>
    public bool HasPrevious { get; init; }
}

/// <summary>
/// Lists the jobs that match a filter, newest first (by their ids, which are minted when they are enqueued), a page at a
/// time: each job with its id, name, key, queue, state, attempts, times, last error, postponement and
/// progress, never its stored command or saved state. A page continues after the last job of the page before it, so the first page of a large store answers as fast as that
/// of a small one.
/// </summary>
[Operation(JobsModule.List, Transports = JobsModule.Transports)]
[Description("Lists the durable jobs that match a filter (name, queue, state, key, enqueue and end time, trace), newest first, a page at a time.")]
[ProducesError(JobsErrors.MalformedCursor, ErrorKind.Validation)]
[ProducesError(JobsErrors.InvalidRequest, ErrorKind.Validation)]
[ProducesError(JobsErrors.TenantRequired, ErrorKind.Forbidden)]
internal sealed class ListJobsHandler(JobBrowser jobs, IServiceProvider services) : IHandler<ListJobs, Result<JobPage>> {
    /// <inheritdoc />
    public async ValueTask<Result<JobPage>> HandleAsync(ListJobs query, CancellationToken ct) {
        if (JobsModule.OutsideTenant(services) is { } outside) return outside;
        if (query.Filter?.Refusal() is { } refused) return refused;

        try {
            var (page, items) = await jobs.ListAsync(query.Filter, query, JobsModule.MaxPageSize, ct).ConfigureAwait(false);

            return new JobPage {
                Items = items, StartCursor = page.StartCursor, EndCursor = page.EndCursor, HasNext = page.HasNext,
                HasPrevious = page.HasPrevious
            };
        }
        catch (MalformedCursorException) {
            return AppError.Validation("The cursor is not one this list answered.", JobsErrors.MalformedCursor);
        }
    }
}

/// <summary>Reads one job.</summary>
public sealed record GetJob : IQuery {
    /// <summary>The job's id.</summary>
    [Description("The job's id.")]
    public required Guid Id { get; init; }
}

/// <summary>
/// One job as <c>jobs.get</c> answers it: what <c>jobs.list</c> shows of it, its stored command and the state it saved.
/// </summary>
public sealed record JobDetails {
    /// <summary>The job, as the list shows it.</summary>
    public required JobInfo Job { get; init; }

    /// <summary>
    /// The command the job's handler runs, as the store keeps it: the JSON its enqueue wrote. It can hold personal data,
    /// so only this operation answers it.
    /// </summary>
    public required JsonElement Command { get; init; }

    /// <summary>
    /// The state the job saved last (<see cref="IJobContext.SaveAsync{T}"/>), as the store keeps it: where it stopped,
    /// for an operator who decides whether to run it again. <see langword="null"/> when it saved none. Like the command,
    /// only this operation answers it.
    /// </summary>
    public JsonElement? SavedState { get; init; }
}

/// <summary>
/// Reads one job: what the list shows of it, its progress, its stored command, so an operator sees what a retry would do,
/// and the state it saved, so the operator sees where it stopped. A job of another tenant, or of none when called in a
/// tenant, answers as one that does not exist.
/// </summary>
[Operation(JobsModule.Get, Transports = JobsModule.Transports)]
[Description("Reads one durable job by its id: its state, attempts, times, last error, postponement, progress, the command it runs and the state it saved.")]
[ProducesError(JobsErrors.NotFound, ErrorKind.NotFound)]
[ProducesError(JobsErrors.TenantRequired, ErrorKind.Forbidden)]
internal sealed class GetJobHandler(JobBrowser jobs, IServiceProvider services) : IHandler<GetJob, Result<JobDetails>> {
    /// <inheritdoc />
    public async ValueTask<Result<JobDetails>> HandleAsync(GetJob query, CancellationToken ct) {
        if (JobsModule.OutsideTenant(services) is { } outside) return outside;
        if (await jobs.FindAsync(query.Id, ct).ConfigureAwait(false) is not { } found)
            return AppError.NotFound($"No job has the id {query.Id}.", JobsErrors.NotFound);

        var (job, stored, savedState) = found;
        using var command = JsonDocument.Parse(stored);
        JsonElement? state = null;
        if (savedState is not null) {
            using var saved = JsonDocument.Parse(savedState);
            state = saved.RootElement.Clone();
        }

        return new JobDetails { Job = job, Command = command.RootElement.Clone(), SavedState = state };
    }
}

/// <summary>Lets one failed, interrupted or cancelled job wait again.</summary>
public sealed record RetryJob : ICommand {
    /// <summary>The job's id.</summary>
    [Description("The job's id.")]
    public required Guid Id { get; init; }
}

/// <summary>What <c>jobs.retry</c> did.</summary>
public sealed record RetriedJob {
    /// <summary>What <see cref="IJobs.RetryAsync"/> answered.</summary>
    public required JobRetryOutcome Outcome { get; init; }

    /// <summary>
    /// The workflow run to repair instead, under <see cref="JobRetryOutcome.RecordedByParent"/>: it has recorded how the job
    /// ended, or has ended itself. <see langword="null"/> for every other outcome.
    /// </summary>
    public JobParent? Parent { get; init; }
}

/// <summary>
/// Lets a failed, interrupted or cancelled job wait again, due now, with a fresh number of attempts: what
/// <see cref="IJobs.RetryAsync"/> does, and its outcome.
/// </summary>
[Operation(JobsModule.Retry, Transports = JobsModule.Transports)]
[Auditable(RequiresTrail = false)]
[Description("Lets one failed, interrupted or cancelled durable job wait again, due now, and answers the outcome.")]
[ProducesError(JobsErrors.TenantRequired, ErrorKind.Forbidden)]
internal sealed class RetryJobHandler(IJobs jobs, IAuditScope audit, IServiceProvider services)
    : IHandler<RetryJob, Result<RetriedJob>> {
    /// <inheritdoc />
    public async ValueTask<Result<RetriedJob>> HandleAsync(RetryJob command, CancellationToken ct) {
        audit.SetResourceId(command.Id.ToString());
        if (JobsModule.OutsideTenant(services) is { } outside) return outside;

        var outcome = await jobs.RetryAsync(command.Id, ct).ConfigureAwait(false);
        audit.AddDetail("outcome", outcome.ToString());
        return new RetriedJob {
            Outcome = outcome,
            Parent = outcome == JobRetryOutcome.RecordedByParent
                ? (await jobs.GetAsync(command.Id, ct).ConfigureAwait(false))?.Parent
                : null
        };
    }
}

/// <summary>Cancels one job.</summary>
public sealed record CancelJob : ICommand {
    /// <summary>The job's id.</summary>
    [Description("The job's id.")]
    public required Guid Id { get; init; }
}

/// <summary>What <c>jobs.cancel</c> did.</summary>
public sealed record CancelledJob {
    /// <summary>What <see cref="IJobs.CancelAsync"/> answered.</summary>
    public required JobCancelOutcome Outcome { get; init; }
}

/// <summary>
/// Cancels a job: a waiting one never runs, a running one is asked to stop and ends as cancelled once its handler stops,
/// and one that failed or was interrupted and blocks the jobs behind it in its ordered key is skipped, so they go on.
/// What <see cref="IJobs.CancelAsync"/> does, and its outcome.
/// </summary>
[Operation(JobsModule.Cancel, Transports = JobsModule.Transports)]
[Auditable(RequiresTrail = false)]
[Description("Cancels one durable job: a waiting job never runs, a running one is asked to stop, and a failed one that blocks the jobs of its ordered key is skipped. Answers the outcome.")]
[ProducesError(JobsErrors.TenantRequired, ErrorKind.Forbidden)]
internal sealed class CancelJobHandler(IJobs jobs, IAuditScope audit, IServiceProvider services)
    : IHandler<CancelJob, Result<CancelledJob>> {
    /// <inheritdoc />
    public async ValueTask<Result<CancelledJob>> HandleAsync(CancelJob command, CancellationToken ct) {
        audit.SetResourceId(command.Id.ToString());
        if (JobsModule.OutsideTenant(services) is { } outside) return outside;

        var outcome = await jobs.CancelAsync(command.Id, ct).ConfigureAwait(false);
        audit.AddDetail("outcome", outcome.ToString());
        return new CancelledJob { Outcome = outcome };
    }
}

/// <summary>Lets every failed, interrupted or cancelled job of a filter wait again.</summary>
public sealed record RetryJobs : ICommand {
    /// <summary>Which jobs, as <c>jobs.list</c> takes it; at least one part set.</summary>
    [Description("Which jobs, as jobs.list takes it; at least one part must be set.")]
    public required JobFilter Filter { get; init; }

    /// <summary>The <see cref="RetriedJobs.Next"/> of the call before, to go on after the jobs it looked at.</summary>
    [Description("The next of the call before, to go on after the jobs it looked at.")]
    public string? After { get; init; }

    /// <summary>
    /// Counts the jobs the call would look at, up to <see cref="JobsModule.MaxJobsPerChange"/>, and changes none: the
    /// answer's <see cref="RetriedJobs.Matched"/> and <see cref="RetriedJobs.More"/>, every outcome zero. A page asks it before it
    /// asks the operator to confirm the change (spec 0082, FR-032).
    /// </summary>
    [Description("Only count the jobs the call would look at, at most 1000, and change none.")]
    public bool CountOnly { get; init; } = false;
}

/// <summary>What <c>jobs.retryMany</c> did: how many jobs it retried, and how many it did not, by outcome.</summary>
public sealed record RetriedJobs {
    /// <summary>The jobs that wait again (<see cref="JobRetryOutcome.Waiting"/>).</summary>
    public required int Retried { get; init; }

    /// <summary>The jobs that had not ended, or ended with success or as superseded, meanwhile.</summary>
    public required int NotRetryable { get; init; }

    /// <summary>The jobs a newer job of their key waits in place of; they stay as they are.</summary>
    public required int NewerWaits { get; init; }

    /// <summary>
    /// The jobs of workflow steps whose run has recorded how they ended, or has ended itself; they stay as they are, and the
    /// run is what is repaired (<see cref="JobRetryOutcome.RecordedByParent"/>).
    /// </summary>
    public required int RecordedByParent { get; init; }

    /// <summary>The jobs that were deleted meanwhile.</summary>
    public required int NotFound { get; init; }

    /// <summary>
    /// The jobs the call looked at, at most <see cref="JobsModule.MaxJobsPerChange"/>: the sum of the outcomes, or with
    /// <c>CountOnly</c> the jobs it would look at.
    /// </summary>
    public required int Matched { get; init; }

    /// <summary>Whether more jobs match than the call looked at: at most <see cref="JobsModule.MaxJobsPerChange"/>.</summary>
    public required bool More { get; init; }

    /// <summary>
    /// When <see cref="More"/>: the cursor to send as <see cref="RetryJobs.After"/> to go on after the jobs this call looked
    /// at; <see langword="null"/> otherwise.
    /// </summary>
    public string? Next { get; init; }
}

/// <summary>
/// Lets every failed, interrupted or cancelled job of a filter wait again, due now, newest first, each on its own and at
/// most <see cref="JobsModule.MaxJobsPerChange"/> in one call: a job that cannot be retried stays as it is, is counted
/// under its outcome, and does not stop the others. An empty filter is refused, so no call retries every job by mistake.
/// </summary>
/// <remarks>
/// It runs without a transaction of its own: each job is changed as <see cref="IJobs.RetryAsync"/> changes it alone, and
/// is retried once that returns, whatever happens to the jobs after it.
/// </remarks>
[Operation(JobsModule.RetryMany, Transports = JobsModule.Transports)]
[NoTransaction]
[Auditable(RequiresTrail = false)]
[Description("Lets every failed, interrupted or cancelled durable job that matches a filter wait again, at most 1000 in one call, and counts the outcomes.")]
[ProducesError(JobsErrors.EmptyFilter, ErrorKind.Validation)]
[ProducesError(JobsErrors.InvalidRequest, ErrorKind.Validation)]
[ProducesError(JobsErrors.MalformedCursor, ErrorKind.Validation)]
[ProducesError(JobsErrors.TenantRequired, ErrorKind.Forbidden)]
internal sealed class RetryJobsHandler(JobBrowser browser, IJobs jobs, IAuditScope audit, IServiceProvider services)
    : IHandler<RetryJobs, Result<RetriedJobs>> {
    /// <inheritdoc />
    public async ValueTask<Result<RetriedJobs>> HandleAsync(RetryJobs command, CancellationToken ct) {
        if (JobsModule.OutsideTenant(services) is { } outside) return outside;
        if (ChangeByFilter.Refuse(command.Filter, command.After, out var after) is { } refused) return refused;

        command.Filter.AddTo(audit);
        var (ids, more) = await browser.MatchingAsync(command.Filter, JobBrowser.Retryable, after,
                JobsModule.MaxJobsPerChange, ct)
            .ConfigureAwait(false);
        if (command.CountOnly) {
            ChangeByFilter.RecordCount(audit, ids.Count, more);
            return new RetriedJobs {
                Retried = 0, NotRetryable = 0, NewerWaits = 0, RecordedByParent = 0, NotFound = 0, Matched = ids.Count, More = more,
                Next = more ? ChangeByFilter.Cursor(ids[^1]) : null
            };
        }

        int retried = 0, notRetryable = 0, newerWaits = 0, recordedByParent = 0, notFound = 0;
        var part = await ChangeByFilter.ChangeAsync(audit, ids, more, command.After, async id => {
            switch (await jobs.RetryAsync(id, CancellationToken.None).ConfigureAwait(false)) {
                case JobRetryOutcome.Waiting: retried++; break;
                case JobRetryOutcome.NotRetryable: notRetryable++; break;
                case JobRetryOutcome.NewerWaits: newerWaits++; break;
                case JobRetryOutcome.RecordedByParent: recordedByParent++; break;
                default: notFound++; break;
            }
        }, () => [
            ("retried", retried), ("notRetryable", notRetryable), ("newerWaits", newerWaits), ("recordedByParent", recordedByParent),
            ("notFound", notFound)
        ], ct).ConfigureAwait(false);

        return new RetriedJobs {
            Retried = retried, NotRetryable = notRetryable, NewerWaits = newerWaits, RecordedByParent = recordedByParent, NotFound = notFound,
            Matched = part.Matched, More = part.More, Next = part.Next
        };
    }
}

/// <summary>
/// Cancels every waiting or running job of a filter, and every failed or interrupted one that blocks the jobs of its
/// ordered key.
/// </summary>
public sealed record CancelJobs : ICommand {
    /// <summary>Which jobs, as <c>jobs.list</c> takes it; at least one part set.</summary>
    [Description("Which jobs, as jobs.list takes it; at least one part must be set.")]
    public required JobFilter Filter { get; init; }

    /// <summary>The <see cref="CancelledJobs.Next"/> of the call before, to go on after the jobs it looked at.</summary>
    [Description("The next of the call before, to go on after the jobs it looked at.")]
    public string? After { get; init; }

    /// <summary>
    /// Counts the jobs the call would look at, up to <see cref="JobsModule.MaxJobsPerChange"/>, and changes none: the
    /// answer's <see cref="CancelledJobs.Matched"/> and <see cref="CancelledJobs.More"/>, every outcome zero. A page asks it before it
    /// asks the operator to confirm the change (spec 0082, FR-032).
    /// </summary>
    [Description("Only count the jobs the call would look at, at most 1000, and change none.")]
    public bool CountOnly { get; init; } = false;
}

/// <summary>What <c>jobs.cancelMany</c> did: how many jobs it cancelled, and how many it did not, by outcome.</summary>
public sealed record CancelledJobs {
    /// <summary>The waiting jobs, and the failed ones that blocked others, that now never run (<see cref="JobCancelOutcome.Cancelled"/>).</summary>
    public required int Cancelled { get; init; }

    /// <summary>The running jobs that were asked to stop; each ends as cancelled once its handler stops.</summary>
    public required int StopRequested { get; init; }

    /// <summary>The jobs that ended meanwhile.</summary>
    public required int AlreadyEnded { get; init; }

    /// <summary>The jobs that were deleted meanwhile.</summary>
    public required int NotFound { get; init; }

    /// <summary>
    /// The jobs the call looked at, at most <see cref="JobsModule.MaxJobsPerChange"/>: the sum of the outcomes, or with
    /// <c>CountOnly</c> the jobs it would look at.
    /// </summary>
    public required int Matched { get; init; }

    /// <summary>Whether more jobs match than the call looked at: at most <see cref="JobsModule.MaxJobsPerChange"/>.</summary>
    public required bool More { get; init; }

    /// <summary>
    /// When <see cref="More"/>: the cursor to send as <see cref="CancelJobs.After"/> to go on after the jobs this call
    /// looked at; <see langword="null"/> otherwise.
    /// </summary>
    public string? Next { get; init; }
}

/// <summary>
/// Cancels every waiting or running job of a filter, newest first, each on its own and at most
/// <see cref="JobsModule.MaxJobsPerChange"/> in one call: a waiting job never runs, a running one is asked to stop, and a
/// failed or interrupted one that blocks the jobs behind it in its ordered key is skipped. An empty filter is refused, so no call cancels every job by mistake.
/// </summary>
/// <remarks>
/// It runs without a transaction of its own: each job is changed as <see cref="IJobs.CancelAsync"/> changes it alone.
/// </remarks>
[Operation(JobsModule.CancelMany, Transports = JobsModule.Transports)]
[NoTransaction]
[Auditable(RequiresTrail = false)]
[Description("Cancels every waiting or running durable job that matches a filter, and every failed one that blocks the jobs of its ordered key, at most 1000 in one call, and counts the outcomes.")]
[ProducesError(JobsErrors.EmptyFilter, ErrorKind.Validation)]
[ProducesError(JobsErrors.InvalidRequest, ErrorKind.Validation)]
[ProducesError(JobsErrors.MalformedCursor, ErrorKind.Validation)]
[ProducesError(JobsErrors.TenantRequired, ErrorKind.Forbidden)]
internal sealed class CancelJobsHandler(JobBrowser browser, IJobs jobs, IAuditScope audit, IServiceProvider services)
    : IHandler<CancelJobs, Result<CancelledJobs>> {
    /// <inheritdoc />
    public async ValueTask<Result<CancelledJobs>> HandleAsync(CancelJobs command, CancellationToken ct) {
        if (JobsModule.OutsideTenant(services) is { } outside) return outside;
        if (ChangeByFilter.Refuse(command.Filter, command.After, out var after) is { } refused) return refused;

        command.Filter.AddTo(audit);
        var (ids, more) = await browser.MatchingAsync(command.Filter, JobBrowser.Cancellable, after,
                JobsModule.MaxJobsPerChange, ct)
            .ConfigureAwait(false);
        if (command.CountOnly) {
            ChangeByFilter.RecordCount(audit, ids.Count, more);
            return new CancelledJobs {
                Cancelled = 0, StopRequested = 0, AlreadyEnded = 0, NotFound = 0, Matched = ids.Count, More = more,
                Next = more ? ChangeByFilter.Cursor(ids[^1]) : null
            };
        }

        int cancelled = 0, stopRequested = 0, alreadyEnded = 0, notFound = 0;
        var part = await ChangeByFilter.ChangeAsync(audit, ids, more, command.After, async id => {
            switch (await jobs.CancelAsync(id, CancellationToken.None).ConfigureAwait(false)) {
                case JobCancelOutcome.Cancelled: cancelled++; break;
                case JobCancelOutcome.StopRequested: stopRequested++; break;
                case JobCancelOutcome.AlreadyEnded: alreadyEnded++; break;
                default: notFound++; break;
            }
        }, () => [
            ("cancelled", cancelled), ("stopRequested", stopRequested), ("alreadyEnded", alreadyEnded), ("notFound", notFound)
        ], ct).ConfigureAwait(false);

        return new CancelledJobs {
            Cancelled = cancelled, StopRequested = stopRequested, AlreadyEnded = alreadyEnded, NotFound = notFound,
            Matched = part.Matched, More = part.More, Next = part.Next
        };
    }
}

// What a change by filter did: how many it looked at, whether more match, and where to go on.
internal readonly record struct ChangedPart(int Matched, bool More, string? Next);

// What the changes by filter share: the refusals, the cursor, the change of one after the other and the audit record's counts.
internal static class ChangeByFilter {
    /// <summary>
    /// Changes one after the other, and stops where the caller went away. Each commits on its own, so what was changed is
    /// answered, and with it recorded, in place of a cancelled call, which leaves no audit entry. A change that throws leaves
    /// the counts so far for the entry of the failure. <paramref name="change"/> does without the caller's token, so one that
    /// is begun is finished and counted; <paramref name="counts"/> answers the outcomes so far, by name.
    /// </summary>
    public static async ValueTask<ChangedPart> ChangeAsync(IAuditScope audit, IReadOnlyList<Guid> ids, bool more, string? after,
        Func<Guid, ValueTask> change, Func<(string Name, int Count)[]> counts, CancellationToken ct) {
        // Nothing has changed yet, so a call that is cancelled here is one.
        ct.ThrowIfCancellationRequested();
        var changed = 0;
        try {
            foreach (var id in ids) {
                if (ct.IsCancellationRequested) break;

                await change(id).ConfigureAwait(false);
                changed++;
            }
        }
        finally {
            if (changed < ids.Count) {
                more = true;
                audit.AddDetail("interrupted", "true");
            }

            Record(audit, changed, more, counts());
        }

        return new ChangedPart(changed, more, !more ? null : changed > 0 ? Cursor(ids[changed - 1]) : after);
    }

    // An empty filter (FR-010), or a cursor this change did not answer.
    public static AppError? Refuse(JobFilter filter, string? cursor, out Guid? after) {
        var known = TryReadCursor(cursor, out after);
        if (filter.IsEmpty)
            return AppError.Validation(
                "The filter names no part: name a job, a queue, a state, a key or a time range, so the call does not change "
                + "every job of the store.", JobsErrors.EmptyFilter);
        if (filter.Refusal() is { } refused) return refused;

        return known ? null : AppError.Validation("The cursor is not one this change answered.", JobsErrors.MalformedCursor);
    }

    // The id a cursor holds, null for none; false for a cursor nobody answered.
    public static bool TryReadCursor(string? cursor, out Guid? id) {
        var known = Guid.TryParseExact(cursor, "N", out var last);
        id = known ? last : null;
        return known || cursor is null;
    }

    // The id of the last job a call looked at; the next call goes on after it, in the same newest-first order.
    public static string Cursor(Guid last) {
        return last.ToString("N", CultureInfo.InvariantCulture);
    }

    // A count without a change (CountOnly) is still a call of the changing operation, so its audit record says that it
    // only counted: the record of an audited operation is written on every success, and a count is one.
    public static void RecordCount(IAuditScope audit, int matched, bool more) {
        if (!audit.IsActive) return;

        audit.AddDetail("countOnly", "true");
        Record(audit, matched, more);
    }

    public static void Record(IAuditScope audit, int matched, bool more, params ReadOnlySpan<(string Name, int Count)> counts) {
        if (!audit.IsActive) return;

        audit.AddDetail("matched", matched.ToString(CultureInfo.InvariantCulture));
        audit.AddDetail("more", more ? "true" : "false");
        foreach (var (name, count) in counts) audit.AddDetail(name, count.ToString(CultureInfo.InvariantCulture));
    }
}
