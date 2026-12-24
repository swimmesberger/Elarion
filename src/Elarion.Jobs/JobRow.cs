using Elarion.Abstractions.Jobs;
using Elarion.Sql;

namespace Elarion.Jobs;

/// <summary>
/// One job as the store keeps it: a row of <c>elarion_jobs</c>, which the package's migration stream creates (ADR-0221).
/// </summary>
/// <remarks>
/// <see cref="Attempt"/> counts starts and is the fence: every write of a running job after its claim is guarded by
/// <see cref="Id"/>, <see cref="WorkerId"/> and <see cref="Attempt"/>, so a run that was taken over changes nothing.
/// <see cref="Failures"/> is compared with the job's number of attempts and <see cref="Losses"/> with three, so a lost
/// worker uses up no attempt.
/// <para>
/// The job's saved state (<c>saved_state</c>, spec 0082) is a column of the table but no member of the record: the claim
/// and every list read the record's columns, and a state of up to 64 KB is read only when a run loads it
/// (<see cref="SqlJobRun"/>) or an operator reads one job. So is the answer a job that is a workflow step keeps for its
/// run (<c>answer</c>, spec 0083), which only the run's next advance reads.
/// </para>
/// </remarks>
[SqlRecord("elarion_jobs")]
internal sealed partial record JobRow {
    /// <summary>The job's id, the same in every attempt.</summary>
    [SqlKey]
    public required Guid Id { get; init; }

    /// <summary>The job's name when it was enqueued: its current name, or a former one after a rename.</summary>
    public required string Name { get; init; }

    /// <summary>The key (<c>scope:value</c>, or the scope alone), or <see langword="null"/> without <c>[JobKey]</c>.</summary>
    public string? JobKey { get; init; }

    /// <summary>The queue the job waits in.</summary>
    public required string Queue { get; init; }

    /// <summary>The command as JSON.</summary>
    public required string Command { get; init; }

    /// <summary>The state, one of <see cref="JobStates"/>.</summary>
    public required string State { get; init; }

    /// <summary>Whether at most one job of the tenant, name and key may wait (<c>Keep</c>, <c>Replace</c> or <c>Merge</c>).</summary>
    public required bool SingleWaiting { get; init; }

    /// <summary>The time before which the job does not start; the application's clock.</summary>
    public required DateTimeOffset DueOnUtc { get; init; }

    /// <summary>How often a worker started the job; the fence of its writes.</summary>
    public required int Attempt { get; init; }

    /// <summary>The failed attempts, compared with the job's number of attempts.</summary>
    public required int Failures { get; init; }

    /// <summary>The runs a dead worker lost, compared with three.</summary>
    public required int Losses { get; init; }

    /// <summary>The worker that runs or last ran the job.</summary>
    public Guid? WorkerId { get; init; }

    /// <summary>Whether someone asked a running job to stop.</summary>
    public required bool CancelRequested { get; init; }

    /// <summary>When the job was enqueued.</summary>
    public required DateTimeOffset EnqueuedOnUtc { get; init; }

    /// <summary>When the last attempt started.</summary>
    public DateTimeOffset? StartedOnUtc { get; init; }

    /// <summary>When the job ended.</summary>
    public DateTimeOffset? EndedOnUtc { get; init; }

    /// <summary>The error of the last failed attempt, as <see cref="JobErrorText"/> writes it.</summary>
    public string? Error { get; init; }

    /// <summary>The W3C <c>traceparent</c> of the enqueue, which every attempt continues.</summary>
    public string? TraceParent { get; init; }

    /// <summary>The user whose command enqueued the job, for the audit trail; the job never runs as that user.</summary>
    public string? EnqueuedBy { get; init; }

    /// <summary>The tenant the job was enqueued in; its runs enter it.</summary>
    public string? TenantId { get; init; }

    /// <summary>
    /// The time a schedule's run was planned for, the latest of the times it covers (spec 0069, FR-016); <see langword="null"/>
    /// for a job enqueued otherwise.
    /// </summary>
    public DateTimeOffset? PlannedFor { get; init; }

    /// <summary>The schedule that enqueued the job, by its row's name; <see langword="null"/> for a job a caller enqueued.</summary>
    public string? ScheduleName { get; init; }

    /// <summary>The percentage of the latest progress report (spec 0082, FR-022), from 0 to 100, or <see langword="null"/>.</summary>
    public int? ProgressPercent { get; init; }

    /// <summary>The text of the latest progress report, or <see langword="null"/>.</summary>
    public string? ProgressText { get; init; }

    /// <summary>When the job reported its latest progress, on the application's clock; <see langword="null"/> before the first report.</summary>
    public DateTimeOffset? ProgressOnUtc { get; init; }

    /// <summary>
    /// The job that waits for this one to end: the job of the workflow run whose step this job runs (spec 0083, FR-012);
    /// <see langword="null"/> for every other job. The end of this job makes that one due (<c>tr_elarion_jobs_wake_parent</c>).
    /// </summary>
    public Guid? ParentId { get; init; }

    /// <summary>
    /// Whether the job waits because its handler postponed it last (spec 0092); set with that end and cleared by the claim,
    /// so it says nothing of a job that does not wait.
    /// </summary>
    public bool Postponed { get; init; }

    /// <summary>How often the job was postponed since it was enqueued, retried by an operator or given a new command.</summary>
    public int PostponedCount { get; init; }

    /// <summary>How long it was postponed in all, in milliseconds, compared with the job's <c>MaxPostponed</c>.</summary>
    public long PostponedMs { get; init; }

    /// <summary>What the handler said when it postponed the job last.</summary>
    public string? PostponedReason { get; init; }

    /// <summary>The role whose holder alone runs the job (spec 0104), or <see langword="null"/>.</summary>
    public string? Role { get; init; }

    /// <summary>
    /// The job's place among the jobs of its key (spec 0104): <see langword="null"/> where the key has no order, more than
    /// zero while the job holds the place, negative once it gave it up. Zero, which only a statement writes, asks for one
    /// (<see cref="JobOrder.AskForPlace"/>).
    /// </summary>
    public long? OrderNo { get; init; }

    /// <summary>Whether a final failure of the job gives its place up (<c>ContinueAfterFailure</c>).</summary>
    public bool OrderContinues { get; init; }

    /// <summary>
    /// The time the job is due once no job of its key is before it; <see langword="null"/> for a job that is not blocked.
    /// <see cref="DueOnUtc"/> is <see cref="JobStatements.NotDue"/> meanwhile.
    /// </summary>
    public DateTimeOffset? BlockedDueOnUtc { get; init; }

    /// <summary>
    /// The row as <see cref="IJobs.GetAsync"/> answers it; the limit of its postponement is the one the job of
    /// <paramref name="catalog"/> declares.
    /// </summary>
    public JobInfo ToInfo(JobCatalog catalog) {
        return new JobInfo {
            Id = Id,
            Name = Name,
            Key = JobKey,
            Queue = Queue,
            Role = Role,
            State = JobStates.Parse(State),
            Attempts = Attempt,
            EnqueuedAt = EnqueuedOnUtc,
            DueAt = BlockedDueOnUtc ?? DueOnUtc,
            Blocked = BlockedDueOnUtc is not null,
            HoldsKey = OrderNo > 0 && State is JobStates.Failed or JobStates.Interrupted,
            StartedAt = StartedOnUtc,
            EndedAt = EndedOnUtc,
            PlannedFor = PlannedFor,
            LastError = JobErrorText.Read(Error),
            Postponement = PostponedCount == 0
                ? null
                : new JobPostponement {
                    Waits = Postponed && State == JobStates.Waiting,
                    Count = PostponedCount,
                    Total = TimeSpan.FromMilliseconds(PostponedMs),
                    Limit = catalog.TryGetByName(Name, out var descriptor) ? descriptor.MaxPostponed : null,
                    Reason = PostponedReason
                },
            Progress = ProgressOnUtc is { } reportedAt
                ? new JobProgress { Percent = ProgressPercent, Text = ProgressText, ReportedAt = reportedAt }
                : null,
            ParentId = ParentId
        };
    }
}

/// <summary>The states as the store writes them: text, so an operator reads the table as the API names it.</summary>
internal static class JobStates {
    public const string Waiting = "waiting";
    public const string Running = "running";
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";
    public const string Interrupted = "interrupted";
    public const string Cancelled = "cancelled";
    public const string Superseded = "superseded";

    public static JobState Parse(string state) {
        return state switch {
            Waiting => JobState.Waiting,
            Running => JobState.Running,
            Succeeded => JobState.Succeeded,
            Failed => JobState.Failed,
            Interrupted => JobState.Interrupted,
            Cancelled => JobState.Cancelled,
            Superseded => JobState.Superseded,
            _ => throw new InvalidOperationException($"The job store holds the unknown state '{state}'.")
        };
    }

    public static string Of(JobState state) {
        return state switch {
            JobState.Waiting => Waiting,
            JobState.Running => Running,
            JobState.Succeeded => Succeeded,
            JobState.Failed => Failed,
            JobState.Interrupted => Interrupted,
            JobState.Cancelled => Cancelled,
            JobState.Superseded => Superseded,
            _ => throw new ArgumentOutOfRangeException(nameof(state), state, null)
        };
    }
}
