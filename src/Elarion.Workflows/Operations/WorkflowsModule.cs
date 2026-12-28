using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Modules;
using Elarion.Abstractions.Workflows;

namespace Elarion.Workflows.Operations;

/// <summary>
/// The Workflows module (spec 0165): the operations an operator, a script, a page and an agent's MCP client call to look at
/// and operate the application's workflow runs. A host has it when it names it
/// (<c>[assembly: OptInModules("Workflows")]</c>, ADR-0317) and a SQL database; each operation requires the permission of its
/// own name, which no role holds until the host grants it, alone or through the sets <c>workflows:read</c> and
/// <c>workflows:operate</c> (<c>ElarionPermissionSets.Workflows.Read</c>, <c>ElarionPermissionSets.Workflows.Operate</c>).
/// </summary>
/// <remarks>
/// <para>
/// The operations are on the operation wire, over connections and on MCP; never an agent's own tool. They see what
/// <see cref="IWorkflows"/> sees for the caller: in a tenant that tenant's runs, in no tenant or the system scope every run
/// of the store. Under a store per tenant a run lives in its tenant's store, and a call in no tenant is refused.
/// </para>
/// <para>
/// It is a module of its own, beside <c>Jobs</c>: who may retry a failed job may not for that reason repair a run, and a host
/// names either without the other. A step that runs as a job is in the jobs' list as any job is.
/// </para>
/// <para>
/// Without the module there are no operations, no permissions and no client event, and workflows, their schedules and
/// <see cref="IWorkflows"/> work. In a host with an audit trail every operation that changes something is recorded with the
/// caller, the operation and the run; a host without one is not refused for it.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [assembly: OptInModules("Jobs", "Workflows")]
///
/// builder.AddElarion(elarion =&gt; elarion.UseAuthorization(grants =&gt; grants
///     .Grant("support", ElarionPermissionSets.Workflows.Read)
///     .Grant("operator", ElarionPermissionSets.Workflows.Operate)));
/// </code>
/// </example>
[AppModule("Workflows", OptIn = true)]
[PermissionSet("read", "Look at workflows",
    Description = "List the workflow runs and read one with its input, its steps and their answers. Changes nothing.",
    Permissions = [WorkflowsModule.ListRuns, WorkflowsModule.GetRun])]
[PermissionSet("operate", "Operate workflows",
    Description = "Look at the workflow runs, cancel and signal them, run one again from a step, and let a stalled one go on "
                  + "with the current code.",
    Permissions = [
        WorkflowsModule.ListRuns, WorkflowsModule.GetRun, WorkflowsModule.CancelRun, WorkflowsModule.RetryRunFrom,
        WorkflowsModule.AcceptRunChange, WorkflowsModule.SignalRun
    ])]
public static partial class WorkflowsModule {
    /// <summary>The largest page <c>workflows.runs.list</c> answers: 100 runs. A larger <see cref="Operations.ListRuns.Size"/> is clamped to it.</summary>
    public const int MaxPageSize = 100;

    /// <summary>The operation <c>workflows.runs.list</c>, and its permission: the workflow runs, a page at a time.</summary>
    public const string ListRuns = "workflows.runs.list";

    /// <summary>The operation <c>workflows.runs.get</c>, and its permission: one workflow run with its steps.</summary>
    public const string GetRun = "workflows.runs.get";

    /// <summary>The operation <c>workflows.runs.cancel</c>, and its permission: cancel a workflow run, with or without undo.</summary>
    public const string CancelRun = "workflows.runs.cancel";

    /// <summary>The operation <c>workflows.runs.retryFrom</c>, and its permission: run a workflow run again from a step.</summary>
    public const string RetryRunFrom = "workflows.runs.retryFrom";

    /// <summary>
    /// The operation <c>workflows.runs.acceptChange</c>, and its permission: let a stalled workflow run go on with the new
    /// code from its first step that does not fit.
    /// </summary>
    public const string AcceptRunChange = "workflows.runs.acceptChange";

    /// <summary>The operation <c>workflows.runs.signal</c>, and its permission: send a signal to a workflow run.</summary>
    public const string SignalRun = "workflows.runs.signal";

    /// <summary>The resource of a run, as an audit record, the parent of a step's job and a page's link name it.</summary>
    internal const string RunResource = "workflows.runs";

    /// <summary>The transports of the module's operations: the operation wire, connections and MCP; never an agent's tool.</summary>
    internal const OperationTransports Transports = OperationTransports.Rpc | OperationTransports.Connection | OperationTransports.Mcp;
}
