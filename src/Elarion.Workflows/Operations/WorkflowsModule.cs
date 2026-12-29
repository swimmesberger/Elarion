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
/// <see cref="IWorkflows"/> sees for the caller: in a tenant that tenant's runs, in the system scope every run
/// of the store. Under a store per tenant a run lives in its tenant's store, and a call in no tenant is refused.
/// </para>
/// <para>
/// In a host whose tenants share one store a caller who is in none needs the permission <see cref="AllTenants"/> beside that of
/// the operation, and with it sees and changes the runs of every tenant (ADR-0326). It is in the set <c>workflows:allTenants</c>
/// alone, so neither of the other two gives it. A host without tenants does not ask for it.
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
///
/// // Only in a host with tenants, for the people who work for the whole application:
/// //  .Grant("operator", ElarionPermissionSets.Workflows.AllTenants)
/// </code>
/// </example>
[AppModule("Workflows", OptIn = true)]
[DeclarePermission("workflows", "allTenants")]
[PermissionSet("read", "Look at workflows",
    Description = "List the workflows and their runs, and read a run with its input, its steps and their answers. Changes nothing.",
    Permissions = [WorkflowsModule.ListWorkflows, WorkflowsModule.ListRuns, WorkflowsModule.GetRun])]
[PermissionSet("operate", "Operate workflows",
    Description = "Look at the workflows and their runs, cancel and signal runs, let failed ones go on, run one again from a "
                  + "step, and let stalled ones go on with the current code; cancel, retry and accept for many at once.",
    Permissions = [
        WorkflowsModule.ListWorkflows, WorkflowsModule.ListRuns, WorkflowsModule.GetRun, WorkflowsModule.CancelRun,
        WorkflowsModule.CancelRuns, WorkflowsModule.RetryRun, WorkflowsModule.RetryRuns, WorkflowsModule.RetryRunFrom,
        WorkflowsModule.AcceptRunChange, WorkflowsModule.AcceptRunChanges, WorkflowsModule.SignalRun
    ])]
[PermissionSet("allTenants", "Reach the workflow runs of every tenant",
    Description = "For people who work for the whole application and not in a tenant, beside one of the other sets, which say "
                  + "whether they look or also change. Never for a role that people of a tenant have.",
    Permissions = [WorkflowsModule.AllTenants])]
public static partial class WorkflowsModule {
    /// <summary>The largest page <c>workflows.runs.list</c> answers: 100 runs. A larger <see cref="Operations.ListRuns.Size"/> is clamped to it.</summary>
    public const int MaxPageSize = 100;

    /// <summary>
    /// The most runs one call of <c>workflows.runs.retryMany</c>, <c>workflows.runs.acceptChangeMany</c> or
    /// <c>workflows.runs.cancelMany</c> looks at: 1,000. Its answer says whether more match.
    /// </summary>
    public const int MaxRunsPerChange = 1000;

    /// <summary>The longest time of starts a filter by trace may name: 31 days, since the store has no index of the traces.</summary>
    public const int MaxTraceDays = 31;

    /// <summary>The operation <c>workflows.list</c>, and its permission: the workflows, their signals and how their runs stand.</summary>
    public const string ListWorkflows = "workflows.list";

    /// <summary>The operation <c>workflows.runs.list</c>, and its permission: the workflow runs, a page at a time.</summary>
    public const string ListRuns = "workflows.runs.list";

    /// <summary>The operation <c>workflows.runs.get</c>, and its permission: one workflow run with its steps.</summary>
    public const string GetRun = "workflows.runs.get";

    /// <summary>The operation <c>workflows.runs.cancel</c>, and its permission: cancel a workflow run, with or without undo.</summary>
    public const string CancelRun = "workflows.runs.cancel";

    /// <summary>The operation <c>workflows.runs.cancelMany</c>, and its permission: cancel the open runs of a filter.</summary>
    public const string CancelRuns = "workflows.runs.cancelMany";

    /// <summary>
    /// The operation <c>workflows.runs.retry</c>, and its permission: let a run that failed, was cancelled or is in trouble go on
    /// from its record.
    /// </summary>
    public const string RetryRun = "workflows.runs.retry";

    /// <summary>The operation <c>workflows.runs.retryMany</c>, and its permission: retry the runs of a filter.</summary>
    public const string RetryRuns = "workflows.runs.retryMany";

    /// <summary>The operation <c>workflows.runs.retryFrom</c>, and its permission: run a workflow run again from a step.</summary>
    public const string RetryRunFrom = "workflows.runs.retryFrom";

    /// <summary>
    /// The operation <c>workflows.runs.acceptChange</c>, and its permission: let a stalled workflow run go on with the new
    /// code from its first step that does not fit.
    /// </summary>
    public const string AcceptRunChange = "workflows.runs.acceptChange";

    /// <summary>
    /// The operation <c>workflows.runs.acceptChangeMany</c>, and its permission: let the stalled runs of a filter go on with the
    /// new code.
    /// </summary>
    public const string AcceptRunChanges = "workflows.runs.acceptChangeMany";

    /// <summary>The operation <c>workflows.runs.signal</c>, and its permission: send a signal to a workflow run.</summary>
    public const string SignalRun = "workflows.runs.signal";

    /// <summary>
    /// The permission to reach the runs of every tenant, for a person who works for the whole application and is in no tenant.
    /// It goes beside the permission of an operation and allows none by itself. A caller in a tenant reaches that tenant's runs,
    /// with or without it, and a host without tenants does not ask for it.
    /// </summary>
    /// <remarks>
    /// A person whose sign-in names no tenant, or two, is in no tenant as well, so a role that people of a tenant have must not
    /// hold it. Under a store per tenant there are no runs outside a tenant, and it changes nothing.
    /// </remarks>
    public const string AllTenants = "workflows.allTenants";

    /// <summary>The resource of a run, as an audit record, the parent of a step's job and a page's link name it.</summary>
    internal const string RunResource = "workflows.runs";

    /// <summary>The transports of the module's operations: the operation wire, connections and MCP; never an agent's tool.</summary>
    internal const OperationTransports Transports = OperationTransports.Rpc | OperationTransports.Connection | OperationTransports.Mcp;
}
