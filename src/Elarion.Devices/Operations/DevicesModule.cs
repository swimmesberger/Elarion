using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Modules;

namespace Elarion.Devices.Operations;

/// <summary>
/// The Devices module (spec 0120): the operations an operator, a page and an agent's MCP client call to look at the
/// application's devices and to change them. A host that references <c>Elarion.Devices</c> composes it; each operation
/// requires the permission of its own name, which no role holds until the host grants it, alone or through the sets
/// <c>devices:read</c> and <c>devices:operate</c> (<c>ElarionPermissionSets.Devices.Read</c>,
/// <c>ElarionPermissionSets.Devices.Operate</c>).
/// </summary>
/// <remarks>
/// <para>
/// <b>For people.</b> Every operation and the client event refuse a caller that is a device, whatever it is granted
/// (<see cref="PeoplePolicy"/>): under <c>GrantAllToAuthenticated()</c> a stolen device would otherwise block the others. What
/// a device calls, to pair and to report, are operations of the application.
/// </para>
/// <para>
/// None of them sends a command to a device: what a command does belongs to a permission of the application (spec 0121,
/// FR-042).
/// </para>
/// <para>
/// They see what <see cref="IDevices"/> sees for the caller: in a tenant that tenant's devices, in no tenant or the system
/// scope every device. They are on the operation wire, over connections and on MCP, except <c>devices.issueCode</c>, whose
/// answer lets somebody in and which is not on MCP. In a host with an audit trail every operation that changes something is
/// recorded with the device it named.
/// </para>
/// <para>
/// A host has the module when it names it (<c>[assembly: OptInModules("Devices")]</c>, ADR-0317). Without that line there are
/// no operations, no permissions and no client event, and <see cref="IDevices"/>, the devices' link and their commands work.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [assembly: OptInModules("Devices")]
///
/// builder.AddElarion(elarion =&gt; elarion.UseAuthorization(grants =&gt; grants
///     .Grant("support", ElarionPermissionSets.Devices.Read)
///     .Grant("operator", ElarionPermissionSets.Devices.Operate)));
/// </code>
/// </example>
[AppModule("Devices", OptIn = true)]
[PermissionSet("read", "Look at devices",
    Description = "List the devices, and read one with its status, its history and its commands. Changes nothing.",
    Permissions = [DevicesModule.List, DevicesModule.Get, DevicesModule.History, DevicesModule.Kinds, DevicesModule.ListCommands])]
[PermissionSet("operate", "Operate devices",
    Description = "Look at the devices, create them, issue the codes they are paired with, rename them, block, unblock and "
                  + "retire them, and cancel a command that was not sent yet.",
    Permissions = [
        DevicesModule.List, DevicesModule.Get, DevicesModule.History, DevicesModule.Kinds, DevicesModule.Create, DevicesModule.Rename,
        DevicesModule.AssignKind, DevicesModule.IssueCode, DevicesModule.RevokeCodes, DevicesModule.Block,
        DevicesModule.Unblock, DevicesModule.Retire, DevicesModule.ListCommands, DevicesModule.CancelCommand
    ])]
public static partial class DevicesModule {
    /// <summary>The operation <c>devices.list</c>, and its permission.</summary>
    public const string List = "devices.list";

    /// <summary>The operation <c>devices.get</c>, and its permission.</summary>
    public const string Get = "devices.get";

    /// <summary>The operation <c>devices.history</c>, and its permission.</summary>
    public const string History = "devices.history";

    /// <summary>The operation <c>devices.kinds</c>, and its permission.</summary>
    public const string Kinds = "devices.kinds";

    /// <summary>The operation <c>devices.create</c>, and its permission.</summary>
    public const string Create = "devices.create";

    /// <summary>The operation <c>devices.rename</c>, and its permission.</summary>
    public const string Rename = "devices.rename";

    /// <summary>The operation <c>devices.assignKind</c>, and its permission.</summary>
    public const string AssignKind = "devices.assignKind";

    /// <summary>The operation <c>devices.issueCode</c>, and its permission.</summary>
    public const string IssueCode = "devices.issueCode";

    /// <summary>The operation <c>devices.revokeCodes</c>, and its permission.</summary>
    public const string RevokeCodes = "devices.revokeCodes";

    /// <summary>The operation <c>devices.block</c>, and its permission.</summary>
    public const string Block = "devices.block";

    /// <summary>The operation <c>devices.unblock</c>, and its permission.</summary>
    public const string Unblock = "devices.unblock";

    /// <summary>The operation <c>devices.retire</c>, and its permission.</summary>
    public const string Retire = "devices.retire";

    /// <summary>The operation <c>devices.commands.list</c>, and its permission.</summary>
    public const string ListCommands = "devices.commands.list";

    /// <summary>The operation <c>devices.commands.cancel</c>, and its permission.</summary>
    public const string CancelCommand = "devices.commands.cancel";

    /// <summary>
    /// The policy that refuses a caller that is a device: <c>[RequirePolicy(DevicesModule.PeoplePolicy)]</c>. An application
    /// can put it on an operation of its own that no device may call.
    /// </summary>
    public const string PeoplePolicy = "devices.people";

    /// <summary>The first segment of the module's permissions.</summary>
    internal const string Resource = "devices";

    /// <summary>The first segments of the permissions on the commands of devices.</summary>
    internal const string CommandsResource = "devices.commands";

    /// <summary>The transports of the module's operations, never an agent's own tool.</summary>
    internal const OperationTransports Transports = SecretTransports | OperationTransports.Mcp;

    /// <summary>The transports of an operation whose answer lets somebody in: what a model reads it may repeat.</summary>
    internal const OperationTransports SecretTransports = OperationTransports.Rpc | OperationTransports.Connection;
}

/// <summary>Refuses a caller that is a device (<see cref="DevicesModule.PeoplePolicy"/>).</summary>
[AuthorizationPolicy(DevicesModule.PeoplePolicy)]
internal sealed class PeopleOnlyPolicy : IAuthorizationPolicy {
    /// <inheritdoc />
    public ValueTask<bool> EvaluateAsync(AuthorizationContext context, CancellationToken ct) {
        return ValueTask.FromResult(context.User.GetDeviceId() is null);
    }
}
