using Elarion.Abstractions;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.Resilience;

namespace Elarion.Jobs;

/// <summary>How a run of a job ended, as the worker or the sweep saw it.</summary>
internal enum RunEnd {
    /// <summary>The handler succeeded.</summary>
    Succeeded,

    /// <summary>The handler answered an error or threw.</summary>
    Failed,

    /// <summary>The handler answered <see cref="JobError.RetryAfter"/>: the job is postponed, no failure (spec 0092).</summary>
    Postponed,

    /// <summary>Someone asked the job to stop, and the handler stopped without success.</summary>
    Cancelled,

    /// <summary>A shutdown of this node cut the run off after its grace period.</summary>
    ShutDown,

    /// <summary>The worker that ran it died, or could not renew its lease: the run is lost.</summary>
    Lost
}

/// <summary>What a job's row becomes after a run, before the <c>WhenWaiting</c> rule may supersede a waiting result.</summary>
internal sealed record JobNext {
    public required string State { get; init; }

    /// <summary>The next due time, for <see cref="JobStates.Waiting"/>.</summary>
    public DateTimeOffset? DueAt { get; init; }

    public required int Failures { get; init; }

    public required int Losses { get; init; }

    /// <summary>The error to keep; <see langword="null"/> keeps the one the row has.</summary>
    public AppError? Error { get; init; }

    /// <summary>
    /// The answer of a job that is a workflow step and succeeded, written with its end (spec 0083, FR-012); null for any
    /// other end.
    /// </summary>
    public string? Answer { get; init; }

    /// <summary>
    /// How the job is postponed after this run (spec 0092), for a job that waits because its handler answered
    /// <see cref="JobError.RetryAfter"/>; <see langword="null"/> for any other end, which leaves what the row has.
    /// </summary>
    public JobPostponed? Postponed { get; init; }

    /// <summary>
    /// The hold the same answer puts on the job's queue, written with the end, also when the job ends as failed because it
    /// was postponed too long; <see langword="null"/> for none.
    /// </summary>
    public JobQueueHold? QueueHold { get; init; }

    public bool Waits => State == JobStates.Waiting;
}

/// <summary>How often a job was postponed and for how long in all, and why it is now (spec 0092).</summary>
internal sealed record JobPostponed(int Count, TimeSpan Total, string Reason);

/// <summary>Until when the queue of a job is held, and why (spec 0092).</summary>
internal sealed record JobQueueHold(DateTimeOffset Until, string Reason);

/// <summary>
/// The attempts and delays a job's failures are retried with (FR-029): ten attempts, ten seconds doubling to an hour
/// with jitter, or the named <c>[ResiliencePolicy]</c>'s attempts, delays and timeout.
/// </summary>
internal sealed record JobRetryPolicy {
    public static readonly JobRetryPolicy Default = new() {
        Attempts = 10,
        Delay = TimeSpan.FromSeconds(10),
        Backoff = ResilienceBackoffType.Exponential,
        MaxDelay = TimeSpan.FromHours(1),
        UseJitter = true
    };

    /// <summary>The attempts in all, the first included.</summary>
    public required int Attempts { get; init; }

    public required TimeSpan Delay { get; init; }

    public required ResilienceBackoffType Backoff { get; init; }

    public TimeSpan? MaxDelay { get; init; }

    public bool UseJitter { get; init; }

    /// <summary>How long one attempt may run before its token is cancelled; <see langword="null"/> for no limit.</summary>
    public TimeSpan? Timeout { get; init; }

    public static JobRetryPolicy Of(ResiliencePolicyMetadata policy) {
        ArgumentNullException.ThrowIfNull(policy);
        return policy.Retry is { } retry
            ? new JobRetryPolicy {
                Attempts = Math.Max(1, retry.MaxRetryAttempts + 1),
                Delay = retry.Delay,
                Backoff = retry.Backoff,
                MaxDelay = retry.MaxDelay,
                UseJitter = retry.UseJitter,
                Timeout = policy.Timeout
            }
            : Default with { Attempts = 1, Timeout = policy.Timeout };
    }

    /// <summary>The delay after the <paramref name="failures"/>-th failure, starting at 1.</summary>
    public TimeSpan DelayAfter(int failures, Func<double> random) {
        var factor = Backoff switch {
            ResilienceBackoffType.Constant => 1d,
            ResilienceBackoffType.Linear => failures,
            _ => Math.Pow(2d, Math.Clamp(failures - 1, 0, 30))
        };
        var ticks = Math.Min(Delay.Ticks * factor, TimeSpan.MaxValue.Ticks / 2d);
        if (MaxDelay is { } max) ticks = Math.Min(ticks, max.Ticks);
        // Jitter of ±25 % spreads jobs that failed together, as after an outage, so they are not due at one instant.
        if (UseJitter && ticks > 0) ticks *= 0.75 + random() * 0.5;
        if (MaxDelay is { } cap) ticks = Math.Min(ticks, cap.Ticks);
        return TimeSpan.FromTicks((long)ticks);
    }
}

/// <summary>
/// The one pure function from a run's end, the job's counts and its rules to what its row becomes (ADR-0221, FR-028 to
/// FR-038). The <c>WhenWaiting</c> rule, which may end a waiting result as superseded, is the store's: it needs the
/// table.
/// </summary>
internal static class JobOutcomes {
    /// <summary>A lost worker's runs a job survives; the third loss ends it as interrupted (FR-037).</summary>
    public const int MaxLosses = 3;

    /// <summary>Whether trying again can help: an exception, an internal error, a conflict of concurrent work (FR-028).</summary>
    public static bool IsRetryable(AppError error) {
        ArgumentNullException.ThrowIfNull(error);
        return error.Kind == ErrorKind.Internal
               || (error.Kind == ErrorKind.Conflict && error.Code.StartsWith("concurrency.", StringComparison.Ordinal));
    }

    /// <summary>What the row becomes.</summary>
    /// <param name="end">How the run ended.</param>
    /// <param name="error">The handler's error for <see cref="RunEnd.Failed"/>; an exception is an internal error.</param>
    /// <param name="failures">The failures before this run.</param>
    /// <param name="losses">The lost runs before this run.</param>
    /// <param name="policy">The job's retries.</param>
    /// <param name="onInterrupted">The job's rule for a run that was cut off.</param>
    /// <param name="now">The application's clock.</param>
    /// <param name="random">A value in [0, 1) for the jitter.</param>
    public static JobNext Next(
        RunEnd end,
        AppError? error,
        int failures,
        int losses,
        JobRetryPolicy policy,
        OnInterrupted onInterrupted,
        DateTimeOffset now,
        Func<double> random) {
        ArgumentNullException.ThrowIfNull(policy);
        switch (end) {
            case RunEnd.Succeeded:
                return new JobNext { State = JobStates.Succeeded, Failures = failures, Losses = losses };
            case RunEnd.Cancelled:
                return new JobNext { State = JobStates.Cancelled, Failures = failures, Losses = losses, Error = error };
            case RunEnd.ShutDown:
                // A shutdown is no failure of the job and no death of its process: it uses up nothing.
                return onInterrupted == OnInterrupted.Fail
                    ? new JobNext {
                        State = JobStates.Interrupted, Failures = failures, Losses = losses,
                        Error = AppError.Internal("The run was cut off by a shutdown.", "job.interrupted")
                    }
                    : new JobNext { State = JobStates.Waiting, DueAt = now, Failures = failures, Losses = losses };
            case RunEnd.Lost:
                if (onInterrupted == OnInterrupted.Fail)
                    return new JobNext {
                        State = JobStates.Interrupted, Failures = failures, Losses = losses + 1,
                        Error = AppError.Internal("The run was lost: its process died, or its end could not be recorded.", "job.interrupted")
                    };

                return losses + 1 >= MaxLosses
                    ? new JobNext {
                        State = JobStates.Interrupted, Failures = failures, Losses = losses + 1,
                        Error = AppError.Internal(
                            $"The run was lost {MaxLosses} times: its process died, or its end could not be recorded.", "job.interrupted")
                    }
                    : new JobNext { State = JobStates.Waiting, DueAt = now, Failures = failures, Losses = losses + 1 };
            case RunEnd.Failed:
                var failure = error ?? AppError.InternalError;
                var failed = failures + 1;
                if (!IsRetryable(failure) || failed >= policy.Attempts)
                    return new JobNext { State = JobStates.Failed, Failures = failed, Losses = losses, Error = failure };

                return new JobNext {
                    State = JobStates.Waiting, DueAt = now + policy.DelayAfter(failed, random), Failures = failed,
                    Losses = losses, Error = failure
                };
            default:
                // A postponed run has more to count: Postpone.
                throw new ArgumentOutOfRangeException(nameof(end), end, null);
        }
    }

    /// <summary>
    /// What the row of <paramref name="job"/> becomes when its handler answered <see cref="JobError.RetryAfter"/> (spec
    /// 0092): it waits for the delay with the failures and losses it had, until the delays would add up to more than
    /// <paramref name="limit"/>; then it ends as failed at once, with an error that names the limit and the handler's reason.
    /// A hold of the queue applies in both cases, for no longer than the limit.
    /// </summary>
    /// <param name="job">The job that ran.</param>
    /// <param name="error">The handler's error, one <see cref="JobError.TryGetRetryAfter"/> reads.</param>
    /// <param name="limit">The job's <c>MaxPostponed</c>.</param>
    /// <param name="now">The application's clock.</param>
    public static JobNext Postpone(JobRow job, AppError error, TimeSpan limit, DateTimeOffset now) {
        if (error.Data is not JobRetryAfterData asked)
            throw new ArgumentException("The error asks for no delay.", nameof(error));

        // A second at least, so a service that says "now" is not asked in a loop; the sum counts what is waited.
        var delay = asked.Delay < MinPostponement ? MinPostponement : asked.Delay;
        var hold = asked.HoldQueue ? new JobQueueHold(After(now, delay < limit ? delay : limit), error.Message) : null;
        var before = TimeSpan.FromMilliseconds(job.PostponedMs);
        // Compared by subtraction: the sum of two long delays could overflow.
        if (delay > limit - before)
            return new JobNext {
                State = JobStates.Failed, Failures = job.Failures, Losses = job.Losses, QueueHold = hold,
                Error = AppError.Internal(
                    $"The job was postponed for {before} in all and asked for {delay} more, over its limit of {limit} "
                    + $"(MaxPostponed): {error.Message}", JobError.PostponedTooLongCode)
            };

        return new JobNext {
            State = JobStates.Waiting, DueAt = After(now, delay), Failures = job.Failures, Losses = job.Losses,
            Postponed = new JobPostponed(job.PostponedCount + 1, before + delay, error.Message), QueueHold = hold
        };
    }

    /// <summary>The shortest time a postponed job waits.</summary>
    public static readonly TimeSpan MinPostponement = TimeSpan.FromSeconds(1);

    // A limit of centuries is allowed and pointless; the time stays one both databases can keep.
    private static DateTimeOffset After(DateTimeOffset now, TimeSpan delay) {
        return delay < JobStatements.NotDue - now ? now + delay : JobStatements.NotDue;
    }
}
