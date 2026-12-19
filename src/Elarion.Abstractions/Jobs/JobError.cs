namespace Elarion.Abstractions.Jobs;

/// <summary>
/// The errors a job's handler answers to steer its own retries (ADR-0221).
/// </summary>
public static class JobError {
    /// <summary>The code of <see cref="RetryAfter"/>.</summary>
    public const string RetryAfterCode = "job.retry_after";

    /// <summary>
    /// Asks for the job to run again after <paramref name="delay"/>: the attempt counts as failed and the job waits until
    /// the delay passed, whatever its retry policy would have waited. After the last attempt the job ends as failed.
    /// </summary>
    /// <remarks>
    /// Use it when the handler knows better than the policy: another system answered that it is busy and said for how
    /// long, a file is not there yet. It is an <see cref="ErrorKind.Internal"/> error whose <see cref="AppError.Data"/>
    /// carries the delay, so a direct caller of the handler (a user over a transport) sees an internal error, not a new
    /// kind every transport would have to map. A job that waits for its retry occupies no worker, queue or key.
    /// </remarks>
    /// <param name="delay">How long to wait before the next attempt; not negative.</param>
    /// <param name="message">What the job waits for, kept as the job's last error; a default sentence when omitted.</param>
    /// <returns>The error to return from the handler.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="delay"/> is negative.</exception>
    /// <example>
    /// <code>
    /// if (response.StatusCode == HttpStatusCode.TooManyRequests)
    ///     return JobError.RetryAfter(response.Headers.RetryAfter?.Delta ?? TimeSpan.FromMinutes(5), "The mail service is busy.");
    /// </code>
    /// </example>
    public static AppError RetryAfter(TimeSpan delay, string? message = null) {
        ArgumentOutOfRangeException.ThrowIfLessThan(delay, TimeSpan.Zero);
        return AppError.Create(
            ErrorKind.Internal,
            message ?? "The job asked to run again later.",
            RetryAfterCode,
            new JobRetryAfterData { Delay = delay });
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
}
