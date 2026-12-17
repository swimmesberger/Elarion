namespace Elarion.Abstractions.Jobs;

/// <summary>
/// What happens to a run of a job that a dead process or a shutdown cut off (ADR-0221), declared on the handler with
/// <see cref="JobAttribute.OnInterrupted"/>. An interrupted run is no failure of the job: it does not use up an attempt.
/// </summary>
public enum OnInterrupted {
    /// <summary>
    /// The job waits again and runs on another worker. After its process died three times the job ends as
    /// <see cref="JobState.Interrupted"/>, so a job that kills its process does not kill every process in turn.
    /// </summary>
    Retry,

    /// <summary>
    /// The job ends as <see cref="JobState.Interrupted"/> and does not start again unasked, for work that must not run
    /// twice when nobody knows how far the first run got: a deployment, a migration of a customer's data. Someone looks
    /// at it and runs it again with <see cref="IJobs.RetryAsync"/>. A job that still waits when its process stops is not
    /// interrupted and runs after the restart.
    /// </summary>
    Fail
}
