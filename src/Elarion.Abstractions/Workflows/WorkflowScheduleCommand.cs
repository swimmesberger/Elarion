namespace Elarion.Abstractions.Workflows;

/// <summary>
/// The type under which the job of a scheduled workflow's schedule is known among the jobs (spec 0083, FR-047): one
/// closed type per workflow, named by the build in <see cref="WorkflowDescriptor.ScheduleCommandType"/>. It is never
/// created; the job stores the workflow's input as its command.
/// </summary>
/// <remarks>
/// Every job is known by a command type of its own, which an enqueue by type looks up. A workflow's input type may be
/// shared by several workflows, so it cannot stand for the job of one workflow's schedule; this type, closed over the
/// workflow's class, can, and the build closes it, so nothing makes a generic type while the application runs.
/// </remarks>
/// <typeparam name="TWorkflow">The workflow class whose schedule the job belongs to.</typeparam>
public sealed class WorkflowScheduleCommand<TWorkflow> where TWorkflow : class {
    private WorkflowScheduleCommand() {
    }
}
