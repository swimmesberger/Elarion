using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Modules;

namespace Elarion.Agents.Independent.Operations;

/// <summary>
/// The IndependentAgents module (spec 0167): the operations with which an administrator gives a service account its instructions, turns the
/// agent on and off, and sees what woke it and what it did, without a new version of the application. A host has them when it names the
/// module (<c>[assembly: OptInModules("IndependentAgents")]</c>, ADR-0317) and turns independent agents on with <c>UseAgents</c>; each
/// operation requires the permission of its own name, which no role holds until the host grants it, alone or through the sets
/// <c>independentAgents:read</c> and <c>independentAgents:operate</c>.
/// </summary>
/// <remarks>
/// <para>
/// <b>What an agent reports needs a permission of its own</b> (<see cref="ReadReport"/>), because a model can repeat what it read. Who lacks
/// it sees that there is a report, and what the agent called, but not what it says.
/// </para>
/// <para>
/// The operations are on the operation wire, over connections and on MCP. Only <see cref="ListTasks"/> can also be a tool of an agent that
/// acts for the signed-in user: name it in that agent's selection. No operation of the module is offered to an independent agent. In a host
/// with several stores they answer a call in one of them, for the agents and tasks of that store (ADR-0329).
/// </para>
/// <para>Without the module there are no operations and no permissions for them; <see cref="IndependentAgents"/> does the same from code.</para>
/// </remarks>
/// <example>
/// <code>
/// [assembly: OptInModules("AppPasswords", "IndependentAgents")]
///
/// builder.AddElarion(elarion =&gt; elarion.UseAuthorization(grants =&gt; grants
///     .Grant("support", ElarionPermissionSets.IndependentAgents.Read)
///     .Grant("administrator", ElarionPermissionSets.IndependentAgents.Operate)));
/// </code>
/// </example>
[AppModule("IndependentAgents", OptIn = true)]
[PermissionSet("read", "Look at independent agents",
    Description = "List the agents that act for themselves with their instructions, and see what woke them and what they called. Without their reports. Changes nothing.",
    Permissions = [IndependentAgentsModule.List, IndependentAgentsModule.ListOccasions, IndependentAgentsModule.ListTasks, IndependentAgentsModule.GetTask])]
[PermissionSet("operate", "Operate independent agents",
    Description = "Write the instructions of the agents, turn them on and off, run them, and cancel and repeat their tasks. Whoever writes the instructions uses the rights of the agent's service account, and can have it report whatever it may read.",
    Permissions = [
        IndependentAgentsModule.List, IndependentAgentsModule.ListOccasions, IndependentAgentsModule.ListTasks, IndependentAgentsModule.GetTask,
        IndependentAgentsModule.ReadReport, IndependentAgentsModule.Update, IndependentAgentsModule.TurnOn, IndependentAgentsModule.TurnOff,
        IndependentAgentsModule.RunNow, IndependentAgentsModule.CancelTask, IndependentAgentsModule.RepeatTask
    ])]
public static partial class IndependentAgentsModule {
    /// <summary>The largest page <c>independentAgents.tasks.list</c> answers; a larger size is clamped to it.</summary>
    public const int MaxPageSize = 100;

    /// <summary>The operation <c>independentAgents.list</c>, and its permission.</summary>
    public const string List = "independentAgents.list";

    /// <summary>The operation <c>independentAgents.update</c>, and its permission.</summary>
    public const string Update = "independentAgents.update";

    /// <summary>The operation <c>independentAgents.turnOn</c>, and its permission.</summary>
    public const string TurnOn = "independentAgents.turnOn";

    /// <summary>The operation <c>independentAgents.turnOff</c>, and its permission.</summary>
    public const string TurnOff = "independentAgents.turnOff";

    /// <summary>The operation <c>independentAgents.runNow</c>, and its permission.</summary>
    public const string RunNow = "independentAgents.runNow";

    /// <summary>The operation <c>independentAgents.occasions.list</c>, and its permission.</summary>
    public const string ListOccasions = "independentAgents.occasions.list";

    /// <summary>The operation <c>independentAgents.tasks.list</c>, and its permission.</summary>
    public const string ListTasks = "independentAgents.tasks.list";

    /// <summary>The operation <c>independentAgents.tasks.get</c>, and its permission.</summary>
    public const string GetTask = "independentAgents.tasks.get";

    /// <summary>The operation <c>independentAgents.tasks.cancel</c>, and its permission.</summary>
    public const string CancelTask = "independentAgents.tasks.cancel";

    /// <summary>The operation <c>independentAgents.tasks.repeat</c>, and its permission.</summary>
    public const string RepeatTask = "independentAgents.tasks.repeat";

    /// <summary>The permission to read the report of a task. A report can repeat what the agent read, also what its reader may not read.</summary>
    public const string ReadReport = "independentAgents.tasks.readReport";

    /// <summary>The resource an audit record of a change names, with the id of the service account as its id.</summary>
    public const string Resource = "independentAgents";

    internal const OperationTransports Transports = OperationTransports.Rpc | OperationTransports.Connection | OperationTransports.Mcp;
}

/// <summary>The codes of the errors the module's operations answer, beside those of <see cref="IndependentAgentErrorCodes"/>.</summary>
public static class IndependentAgentOperationErrors {
    /// <summary>A cursor that this list did not answer.</summary>
    public const string MalformedCursor = "independent_agents.malformed_cursor";
}
