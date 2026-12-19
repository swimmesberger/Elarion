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

    public bool Waits => State == JobStates.Waiting;
}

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

                var delay = JobError.TryGetRetryAfter(failure, out var asked) ? asked : policy.DelayAfter(failed, random);
                return new JobNext {
                    State = JobStates.Waiting, DueAt = now + delay, Failures = failed, Losses = losses, Error = failure
                };
            default:
                throw new ArgumentOutOfRangeException(nameof(end), end, null);
        }
    }
}
