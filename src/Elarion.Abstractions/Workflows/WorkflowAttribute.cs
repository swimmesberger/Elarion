namespace Elarion.Abstractions.Workflows;

/// <summary>
/// Makes this class a workflow (spec 0083): a class whose one method, <see cref="IWorkflow{TInput}.RunAsync"/>, sends
/// handlers as named steps. Each step's answer is recorded once, so a run goes on after a crash or a deployment from the
/// steps it has done: every advance of the run calls the method from its start, and a step that has a record answers it
/// without sending its handler again.
/// </summary>
/// <remarks>
/// <para>
/// The class implements <see cref="IWorkflow{TInput}"/> and has a constructor without parameters, or none: a workflow takes
/// no dependencies, so it has nothing to do I/O with but its steps, which is what makes a replay give the same answers. A
/// constructor that takes parameters is the build error <c>ELWF003</c>; a class that does not implement
/// <see cref="IWorkflow{TInput}"/>, is generic, abstract or not reachable from its module's registration is <c>ELWF001</c>.
/// </para>
/// <para>
/// The name is what the store keeps with each run, so it is a stored contract: a name the build cannot read is
/// <c>ELWF001</c>, and two workflows of one compilation with one name or former name are <c>ELWF002</c>. A run is a job of
/// the job store (ADR-0221) stored under the workflow's name, so a workflow and a job share the names of the application:
/// the host refuses to start when a workflow and a job, or two workflows of two modules, share one. Rename a workflow by
/// listing the former name in <see cref="Aliases"/>, so the runs stored under it go on with this class.
/// </para>
/// <para>
/// A workflow belongs to the module whose namespace holds it and is registered with it, so a module that is switched off
/// starts and advances none of its runs. Its input is stored as JSON with the metadata the module's generated JSON
/// context describes.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [Workflow("stacks.safeDeploy")]
/// public sealed class SafeDeploy : IWorkflow&lt;SafeDeploy.Input&gt; {
///     public sealed record Input(Guid StackId, string Version);
///
///     public async ValueTask&lt;Result&gt; RunAsync(Input input, IWorkflowRun run) {
///         var backup = await run.StepAsync("backup", new BackUpStack.Command { StackId = input.StackId });
///         if (!backup.IsSuccess) return backup.Error;
///
///         var deploy = await run.StepAsync("deploy", new DeployStack.Command { StackId = input.StackId, Version = input.Version });
///         return deploy.IsSuccess ? Result.Success() : deploy.Error;
///     }
/// }
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class WorkflowAttribute : Attribute {
    /// <summary>Makes this class a workflow named <paramref name="name"/>.</summary>
    /// <param name="name">
    /// The workflow's stable name, unique among the workflows and jobs of the application: segments of letters, digits,
    /// <c>_</c> and <c>-</c>, each starting with a letter, separated by dots (<c>"stacks.safeDeploy"</c>), at most 128
    /// characters.
    /// </param>
    public WorkflowAttribute(string name) {
        Name = name;
    }

    /// <summary>The workflow's stable name, which the store keeps with every run of it.</summary>
    public string Name { get; }

    /// <summary>
    /// The names this workflow had before. A run stored under one of them goes on with this class, and a start under the
    /// current name finds a run that is open under one of them. Keep a former name until no run of it is open or kept.
    /// </summary>
    public string[] Aliases { get; init; } = [];
}
