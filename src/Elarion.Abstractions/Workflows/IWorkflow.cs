namespace Elarion.Abstractions.Workflows;

/// <summary>
/// The one method of a workflow (spec 0083): what a run does, as steps sent through its <see cref="IWorkflowRun"/>.
/// Declare the class with <see cref="WorkflowAttribute"/>.
/// </summary>
/// <remarks>
/// <para>
/// The method is called again from its start at every advance of a run, and gets the recorded answer of every step it has
/// done, so it must ask for the same steps in the same order when it gets the same answers. Everything it decides on comes
/// from its input, the answers of its steps and <see cref="IWorkflowRun.StartedAt"/>: no clock, no new <see cref="Guid"/>,
/// no <see cref="Random"/> and no await of anything but its run. Do not put a step inside <c>using</c>,
/// <c>try … finally</c> or <c>lock</c>: an advance that ends inside one leaves the method where it stands, and its
/// <c>finally</c> never runs.
/// </para>
/// <para>
/// A success ends the run as succeeded and an error as failed, for good: an error is the method's decision and is not
/// tried again. An exception is a bug, not a decision: the advance is tried again, ten times in all with growing delays, from
/// the method's start, and the steps it has done answer from their records. The run fails after the last one.
/// </para>
/// </remarks>
/// <typeparam name="TInput">The run's input, stored as JSON when the run starts; a class with JSON metadata in its module.</typeparam>
public interface IWorkflow<in TInput> where TInput : class {
    /// <summary>Runs, or replays, the workflow.</summary>
    /// <param name="input">The input the run was started with, read back from its JSON at every advance.</param>
    /// <param name="run">The run: its steps, its key and its start.</param>
    /// <returns>A success, or the error the run ends with.</returns>
    ValueTask<Result> RunAsync(TInput input, IWorkflowRun run);
}
