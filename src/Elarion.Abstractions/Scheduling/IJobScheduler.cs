namespace Elarion.Abstractions.Scheduling;

/// <summary>
/// Controls the runs of recurring and startup jobs (<see cref="ScheduledJobAttribute"/>) in the current process.
/// </summary>
/// <remarks>
/// Work that a request leaves behind is a durable job: a command handler marked <see cref="Jobs.JobAttribute"/> and
/// enqueued through <see cref="Jobs.IJobs"/>, which also follows, cancels and retries it.
/// </remarks>
public interface IJobScheduler {
    /// <summary>
    /// Cancels one run of a recurring or startup job.
    /// </summary>
    /// <remarks>
    /// Pass a <see cref="ScheduledJobRunInfo.RunId"/> from <see cref="IJobSchedulerInspector.GetSnapshot()"/>. If the
    /// run is still queued or dispatching, it is prevented from starting and the job's next occurrence is scheduled as
    /// usual. If it is already active, the scheduler requests cooperative cancellation through the run's execution
    /// token.
    /// </remarks>
    /// <returns><c>true</c> when the run was found and cancellation was requested; otherwise <c>false</c>.</returns>
    ValueTask<bool> CancelRunAsync(Guid runId, CancellationToken ct = default);
}
