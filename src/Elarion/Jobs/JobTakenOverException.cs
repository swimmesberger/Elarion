namespace Elarion.Jobs;

/// <summary>
/// Thrown by the completion stage of a job when its attempt was taken over (ADR-0221): the worker that ran it lost its
/// lease, another worker took the job, and this run finished late. The exception rolls back the handler's transaction,
/// so the late run changes nothing and the job keeps the state of the newer run.
/// </summary>
/// <remarks>
/// Nothing needs to catch it: the worker that dispatched the run expects it. An application's
/// <c>IUnitOfWorkFailureTranslator</c> should let it through; if one answers it with an error, the run still changed
/// nothing, because every later write of the job checks its attempt as well.
/// </remarks>
public sealed class JobTakenOverException : Exception {
    /// <summary>Creates the exception for the job <paramref name="jobId"/> and the attempt that lost it.</summary>
    public JobTakenOverException(Guid jobId, int attempt)
        : base($"The job {jobId} was taken over by another worker while its attempt {attempt} ran; the attempt's work "
               + "was rolled back.") {
        JobId = jobId;
        Attempt = attempt;
    }

    /// <summary>The job whose attempt was taken over.</summary>
    public Guid JobId { get; }

    /// <summary>The attempt that finished late.</summary>
    public int Attempt { get; }
}
