namespace Elarion.Abstractions.Jobs;

/// <summary>
/// The errors a job's handler answers to steer its own retries (ADR-0221).
/// </summary>
public static class JobError {
    /// <summary>The code of <see cref="RetryAfter"/>.</summary>
    public const string RetryAfterCode = "job.retry_after";

    /// <summary>
    /// The code of the error a job ends with when a <see cref="RetryAfter"/> would postpone it for longer in all than its
    /// <see cref="JobAttribute.MaxPostponed"/>.
    /// </summary>
    public const string PostponedTooLongCode = "job.postponed_too_long";

    /// <summary>
    /// Postpones the job: it waits until <paramref name="delay"/> passed and then runs again. The attempt does not count
    /// as failed, so a service that is busy for hours does not use up the job's retries.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Use it when the handler knows when trying again makes sense: another system answered that it is busy and said for
    /// how long, a file is not there yet. A job may be postponed for <see cref="JobAttribute.MaxPostponed"/> in all, one
    /// day unless declared: the delays add up, and the one that would pass the limit ends the job as failed at once
    /// (<see cref="PostponedTooLongCode"/>). A delay below one second waits one second. An error or an exception of
    /// any other kind is a failed attempt, which waits as the job's retries say.
    /// </para>
    /// <para>
    /// A postponed job occupies no worker, no place in its queue's limits and no key. With <paramref name="holdQueue"/>
    /// the other jobs of its queue wait too: no node starts one until the delay passed, so they do not each find out
    /// that the service is busy. Give the jobs that call the service a queue of their own for it. A hold lasts no longer
    /// than <see cref="JobAttribute.MaxPostponed"/>, the longer of two holds counts, running jobs go on, and an operator
    /// ends a hold by resuming the queue.
    /// </para>
    /// <para>
    /// It is an <see cref="ErrorKind.Internal"/> error whose <see cref="AppError.Data"/> carries the delay, so a direct
    /// caller of the handler (a user over a transport) sees an internal error, not a new kind every transport would have
    /// to map.
    /// </para>
    /// </remarks>
    /// <param name="delay">How long to wait before the next attempt; not negative.</param>
    /// <param name="message">
    /// What the job waits for, shown as the reason of its postponement and of the hold; a default sentence when omitted.
    /// </param>
    /// <param name="holdQueue">Whether no other job of the job's queue starts either until the delay passed.</param>
    /// <returns>The error to return from the handler.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="delay"/> is negative.</exception>
    /// <example>
    /// <code>
    /// if (response.StatusCode == HttpStatusCode.TooManyRequests)
    ///     return JobError.RetryAfter(response.Headers.RetryAfter?.Delta ?? TimeSpan.FromMinutes(5),
    ///         "The mail service is busy.", holdQueue: true);
    /// </code>
    /// </example>
    public static AppError RetryAfter(TimeSpan delay, string? message = null, bool holdQueue = false) {
        ArgumentOutOfRangeException.ThrowIfLessThan(delay, TimeSpan.Zero);
        return AppError.Create(
            ErrorKind.Internal,
            message ?? "The job asked to run again later.",
            RetryAfterCode,
            new JobRetryAfterData { Delay = delay, HoldQueue = holdQueue });
    }

    /// <summary>
    /// Reads the delay of an error <see cref="RetryAfter"/> made: <see langword="true"/> with the delay for one, otherwise
    /// <see langword="false"/>.
    /// </summary>
    /// <param name="error">The error a job's handler answered.</param>
    /// <param name="delay">The delay the handler asked for.</param>
    public static bool TryGetRetryAfter(AppError error, out TimeSpan delay) {
        ArgumentNullException.ThrowIfNull(error);
        if (error is { Kind: ErrorKind.Internal, Code: RetryAfterCode, Data: JobRetryAfterData data }) {
            delay = data.Delay;
            return true;
        }

        delay = TimeSpan.Zero;
        return false;
    }
}

/// <summary>The data of <see cref="JobError.RetryAfter"/>: how long the job waits before its next attempt.</summary>
public sealed record JobRetryAfterData {
    /// <summary>How long the job waits before its next attempt.</summary>
    public required TimeSpan Delay { get; init; }

    /// <summary>Whether no other job of the job's queue starts either until the delay passed.</summary>
    public bool HoldQueue { get; init; }
}
