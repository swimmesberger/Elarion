using System.Diagnostics;
using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Queues;
using Elarion.Sql;
using Elarion.StoredErrorJson;

namespace Elarion.Jobs;

/// <summary>
/// The record of a job: what a caller enqueued and what an operator sees (ADR-0275, point 12). Its message, which has the
/// same id, says whether it waits or runs, when it is due and which attempt it is; the record gets that when the job ends.
/// </summary>
[SqlRecord("elarion_jobs")]
internal sealed partial record JobRow {
    [SqlKey]
    public required Guid Id { get; init; }
    public required string Name { get; init; }
    public string? JobKey { get; init; }
    public required string Queue { get; init; }
    public string? Role { get; init; }
    public required string Command { get; init; }

    /// <summary>One of <see cref="JobStates"/>, <see cref="JobStates.Open"/> until the job ends.</summary>
    public required string State { get; init; }
    public required DateTimeOffset EnqueuedOnUtc { get; init; }
    public string? EnqueuedBy { get; init; }
    public string? TenantId { get; init; }
    public Guid? ParentId { get; init; }
    public string? ParentResource { get; init; }

    /// <summary>The trace the job was enqueued in (<see cref="JobTraces"/>).</summary>
    public Guid? TraceId { get; init; }

    /// <summary>The planned time of a scheduled run (spec 0069), and the schedule's name.</summary>
    public DateTimeOffset? PlannedFor { get; init; }
    public string? ScheduleName { get; init; }

    public int? ProgressPercent { get; init; }
    public string? ProgressText { get; init; }
    public DateTimeOffset? ProgressOnUtc { get; init; }

    /// <summary>The attempts of the ends the record has seen: an operator who retries a job starts a new message.</summary>
    public int Attempts { get; init; }
    public DateTimeOffset? DueOnUtc { get; init; }
    public DateTimeOffset? StartedOnUtc { get; init; }
    public DateTimeOffset? EndedOnUtc { get; init; }
    public string? Error { get; init; }
    public int? PostponedCount { get; init; }
    public long? PostponedMs { get; init; }
    public string? PostponedReason { get; init; }

    /// <summary>Whether the job ended and the later ones of its ordered key wait until someone retries or cancels it.</summary>
    public bool HoldsKey { get; init; }

    public bool IsOpen => State == JobStates.Open;

    /// <summary>The job as a caller sees it.</summary>
    /// <param name="catalog">Names the limit of its postponement.</param>
    /// <param name="message">What the queue knows of an open job.</param>
    public JobInfo ToInfo(JobCatalog catalog, MessageInfo? message) {
        var postponement = IsOpen
            ? message?.Postponement
            : PostponedCount is { } count
                ? new MessagePostponement { Count = count, Total = TimeSpan.FromMilliseconds(PostponedMs ?? 0), Reason = PostponedReason }
                : null;
        var state = StateOf(message);
        return new JobInfo {
            Id = Id,
            Name = Name,
            Key = JobKey,
            Queue = Queue,
            Role = Role,
            State = state,
            Attempts = Attempts + (IsOpen ? message?.Attempts ?? 0 : 0),
            EnqueuedAt = EnqueuedOnUtc,
            DueAt = message?.DueAt ?? DueOnUtc ?? EnqueuedOnUtc,
            Blocked = message?.State == MessageState.Blocked,
            HoldsKey = HoldsKey,
            StartedAt = message?.StartedAt ?? StartedOnUtc,
            EndedAt = EndedOnUtc,
            PlannedFor = PlannedFor,
            LastError = IsOpen ? JobErrors.Of(message?.Error) : StoredError.Read(Error),
            Postponement = postponement is null
                ? null
                : new JobPostponement {
                    Waits = state == JobState.Waiting && postponement.Reason is not null,
                    Count = postponement.Count,
                    Total = postponement.Total,
                    Limit = catalog.TryGetByName(Name, out var descriptor) ? descriptor.MaxPostponed : null,
                    Reason = postponement.Reason
                },
            Progress = ProgressOnUtc is { } reportedAt
                ? new JobProgress { Percent = ProgressPercent, Text = ProgressText, ReportedAt = reportedAt }
                : null,
            Parent = JobParentOf(ParentResource, ParentId),
            TraceId = JobTraces.TextOf(TraceId)
        };
    }

    // The resource of a parent whose row names none. Until version 2 of the tables only the workflows enqueued jobs for a
    // parent, and a node of such a build goes on to write rows without it while a deployment runs.
    private const string UnnamedParentResource = "workflows.runs";

    /// <summary>What a job was enqueued for, from its two columns.</summary>
    public static JobParent? JobParentOf(string? resource, Guid? id) {
        return id is { } parent ? new JobParent(resource ?? UnnamedParentResource, parent) : null;
    }

    // An open job without a message is one whose message is gone from a queue store that was emptied by hand.
    private JobState StateOf(MessageInfo? message) {
        if (!IsOpen) return JobStates.Parse(State);

        return message?.State switch {
            MessageState.Running => JobState.Running,
            MessageState.Waiting or MessageState.Blocked => JobState.Waiting,
            MessageState.Dead => JobState.Failed,
            _ => JobState.Interrupted
        };
    }
}

/// <summary>
/// The trace a job is enqueued in, which the record keeps as the sixteen bytes it is: a <see cref="Guid"/> whose digits are
/// those of the trace id.
/// </summary>
internal static class JobTraces {
    /// <summary>The trace of the current activity, or <see langword="null"/> without one.</summary>
    public static Guid? Current =>
        Activity.Current is { IdFormat: ActivityIdFormat.W3C } activity ? Parse(activity.TraceId.ToHexString()) : null;

    /// <summary>The trace of 32 hexadecimal digits; <see langword="null"/> for any other text.</summary>
    public static Guid? Parse(string text) => Guid.TryParseExact(text, "N", out var trace) ? trace : null;

    /// <summary>The trace as every tool writes it: 32 lowercase hexadecimal digits.</summary>
    public static string? TextOf(Guid? trace) => trace?.ToString("N");
}

/// <summary>The states as the record keeps them, and as the job's client event names them.</summary>
internal static class JobStates {
    /// <summary>The job waits or runs; its message says which.</summary>
    public const string Open = "open";
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";
    public const string Interrupted = "interrupted";
    public const string Cancelled = "cancelled";
    public const string Superseded = "superseded";

    public static JobState Parse(string state) {
        return state switch {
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
            JobState.Waiting or JobState.Running => Open,
            JobState.Succeeded => Succeeded,
            JobState.Failed => Failed,
            JobState.Interrupted => Interrupted,
            JobState.Cancelled => Cancelled,
            JobState.Superseded => Superseded,
            _ => throw new ArgumentOutOfRangeException(nameof(state), state, null)
        };
    }

    public static string Of(MessageOutcome outcome) {
        return outcome switch {
            MessageOutcome.Done => Succeeded,
            MessageOutcome.Dead => Failed,
            MessageOutcome.WorkerLost => Interrupted,
            MessageOutcome.Cancelled => Cancelled,
            _ => Superseded
        };
    }
}

/// <summary>The errors of a job, where the queue below it has a word of its own for the same thing.</summary>
internal static class JobErrors {
    public const string Exception = "job.exception";
    public const string Interrupted = "job.interrupted";
    public const string Timeout = "job.timeout";
    public const string Unreadable = "job.unreadable";
    public const string MergeFailed = "job.merge_failed";
    public const string Overtaken = "job.overtaken";

    public static AppError? Of(AppError? error) {
        // The attempt answers it as an error no retry can heal; what is wrong is the application's, not the caller's.
        if (error is { Code: Unreadable }) return AppError.Internal(error.Message, Unreadable);

        var code = error?.Code switch {
            QueueErrors.Exception => Exception,
            QueueErrors.Lost => Interrupted,
            QueueErrors.PostponedTooLong => JobError.PostponedTooLongCode,
            _ => null
        };
        return code is null ? error : AppError.Create(error!.Kind, error.Message, code);
    }
}
