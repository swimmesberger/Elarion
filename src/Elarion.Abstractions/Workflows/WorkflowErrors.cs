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
    /// test the drain throws on it (spec 0083, FR-041); in production the advance is tried again.
    /// </summary>
    public const string ReplayDiffers = "workflow.replay_differs";

    /// <summary>A step's answer has no JSON metadata in the composed host, or its record cannot be read back. The error names the step and the type.</summary>
    public const string AnswerUnreadable = "workflow.answer_unreadable";
}
