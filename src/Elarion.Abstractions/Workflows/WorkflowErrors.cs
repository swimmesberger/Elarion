namespace Elarion.Abstractions.Workflows;

/// <summary>The codes of the errors a workflow run ends with when it breaks a rule of workflows (spec 0083).</summary>
public static class WorkflowErrors {
    /// <summary>The method asked for a step name a second time in one run (FR-014). The error names the step.</summary>
    public const string StepRepeated = "workflow.step_repeated";

    /// <summary>A step's answer is larger than <see cref="IWorkflowRun.MaxAnswerBytes"/> (FR-015). The error names the step and the size.</summary>
    public const string AnswerTooLarge = "workflow.answer_too_large";

    /// <summary>The method asked for one step more than <see cref="IWorkflowRun.MaxSteps"/> (FR-016). The error names the step.</summary>
    public const string TooManySteps = "workflow.too_many_steps";

    /// <summary>
    /// A replay asked for a step that differs from what the run recorded: the method is not deterministic, or a deployment
    /// changed the steps of a running run. The error names the step asked for and the one recorded in its place. In a
    /// test the drain throws on it (spec 0083, FR-041); in production the run stalls instead (FR-030,
    /// <see cref="WorkflowRunState.Stalled"/>), and no run ends with this error.
    /// </summary>
    public const string ReplayDiffers = "workflow.replay_differs";

    /// <summary>
    /// A step's answer has no JSON metadata in the composed host, or its record cannot be read back. The error names the
    /// step and the type. An answer that cannot be recorded fails the run; a recorded answer that no longer reads stalls it
    /// in production (FR-031) and fails it on a test's drain.
    /// </summary>
    public const string AnswerUnreadable = "workflow.answer_unreadable";

    /// <summary>
    /// The job a step runs as was cancelled, by an operator or through <c>IJobs</c> (FR-012): the step answers this failed
    /// result. The error names the step and the job.
    /// </summary>
    public const string StepCancelled = "workflow.step_cancelled";

    /// <summary>
    /// The job a step runs as was superseded by a newer job of its key under its <c>WhenWaiting</c> rule (FR-012): the
    /// step answers this failed result. The error names the step and the job.
    /// </summary>
    public const string StepSuperseded = "workflow.step_superseded";

    /// <summary>
    /// The enqueue of a step's job was answered by another job of its key that waits, under <c>WhenWaiting.Keep</c>,
    /// <c>Replace</c> or <c>Merge</c> (FR-012): a step runs as a job of its own, so nothing was enqueued and the step answers
    /// this failed result. The error names the step, the job and the waiting job.
    /// </summary>
    public const string StepJobTaken = "workflow.step_job_taken";

    /// <summary>
    /// The job a step runs as is gone before the run read its end, deleted by hand or purged (FR-012): the step answers
    /// this failed result. The error names the step and the job.
    /// </summary>
    public const string StepJobMissing = "workflow.step_job_missing";

    /// <summary>
    /// A step's handler is a job of the application's own store (<c>[AcrossTenants]</c>), which no run in a tenant can wait
    /// for (FR-012): the run fails. The error names the step and the job.
    /// </summary>
    public const string StepJobRefused = "workflow.step_job_refused";

    /// <summary>
    /// The method waited for a signal its workflow does not declare as a <c>static readonly</c> field (FR-017): no send
    /// would ever reach the wait, so the run fails. The error names the signal and the workflow.
    /// </summary>
    public const string SignalUndeclared = "workflow.signal_undeclared";

    /// <summary>
    /// The run was cancelled (FR-028): the error a cancelled run ends with, which says whether its undos ran. Its kind is
    /// <see cref="ErrorKind.Conflict"/>.
    /// </summary>
    public const string Cancelled = "workflow.cancelled";

    /// <summary>
    /// An undo failed for good (FR-027): the remaining undos did not run, the run's state says that its undo is
    /// incomplete, and the run ends with this error, which names the undo, its error and the steps whose undo did not run.
    /// </summary>
    public const string UndoFailed = "workflow.undo_failed";
}
