namespace Elarion.Abstractions.Jobs;

/// <summary>The codes of the errors a job ends with that no handler answered (ADR-0221).</summary>
public static class JobError {
    /// <summary>
    /// The code of the error a job ends with when an <see cref="AppError.RetryAfter"/> would postpone it for longer in all
    /// than its <see cref="JobAttribute.MaxPostponed"/>.
    /// </summary>
    public const string PostponedTooLongCode = "job.postponed_too_long";
}
