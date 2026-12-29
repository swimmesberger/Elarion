using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Modules;

namespace Elarion.Settings.Operations;

/// <summary>
/// The Settings module (spec 0163): the operations with which a person sees the settings the application's modules declare and
/// changes one. A host has it when it names it (<c>[assembly: OptInModules("Settings")]</c>, ADR-0317); each operation requires
/// the permission of its own name, which no role holds until the host grants it, alone or through the sets <c>settings:read</c>
/// and <c>settings:operate</c> (<c>ElarionPermissionSets.Settings.Read</c>, <c>ElarionPermissionSets.Settings.Operate</c>).
/// </summary>
/// <remarks>
/// <para>
/// The operations work on the global scope: the values of the whole application, or under a store per tenant those of the
/// caller's tenant. On a database that tenants share, a caller in a tenant is refused also the list, because the values are
/// not that tenant's.
/// </para>
/// <para>
/// A secret's value is in no answer and in no record. A setting the deployment pins, and one its module keeps to itself
/// (<see cref="SettingAttribute.OperatorEditable"/>), are shown and not changed. Each change is one call and one audit record.
/// </para>
/// <para>
/// They are on the operation wire, over connections and on MCP, and never an agent's own tool. Without the module there are no
/// operations and no permissions, and <see cref="ISettingsManager"/> works.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [assembly: OptInModules("Settings")]
///
/// builder.AddElarion(elarion =&gt; elarion.UseAuthorization(grants =&gt; grants
///     .Grant("support", ElarionPermissionSets.Settings.Read)                 // look
///     .Grant("administrator", ElarionPermissionSets.Settings.Operate)));     // look and change
/// </code>
/// </example>
[AppModule("Settings", OptIn = true)]
[PermissionSet("read", "Look at the settings",
    Description = "See the application's settings with the value in force and where it comes from. No secret is shown. Changes "
                  + "nothing.",
    Permissions = [SettingsModule.List])]
[PermissionSet("operate", "Change the settings",
    Description = "See the application's settings, set one and reset one. A secret can be replaced and not read. Each change is "
                  + "recorded.",
    Permissions = [SettingsModule.List, SettingsModule.Set, SettingsModule.Reset])]
public static partial class SettingsModule {
    /// <summary>The operation <c>settings.list</c>, and its permission: the settings with their values in force.</summary>
    public const string List = "settings.list";

    /// <summary>The operation <c>settings.set</c>, and its permission: stores a value for one setting.</summary>
    public const string Set = "settings.set";

    /// <summary>The operation <c>settings.reset</c>, and its permission: removes the stored value of one setting.</summary>
    public const string Reset = "settings.reset";

    /// <summary>The resource an audit record of a change names, with the setting's key as its id.</summary>
    public const string Resource = "settings";

    /// <summary>The transports of the module's operations: the operation wire, connections and MCP; never an agent's tool.</summary>
    internal const OperationTransports Transports = OperationTransports.Rpc | OperationTransports.Connection | OperationTransports.Mcp;
}

/// <summary>
/// The codes of the errors the Settings module's operations answer, beside those of <see cref="SettingErrorCodes"/>.
/// </summary>
public static class SettingsErrors {
    /// <summary>No setting of a module that is on, or of the application, has the key; or it is a person's own.</summary>
    public const string NotFound = "settings.not_found";

    /// <summary>
    /// Only an operation of the module that declares the setting changes it (<see cref="SettingAttribute.OperatorEditable"/>).
    /// </summary>
    public const string NotEditable = "settings.not_editable";

    /// <summary>
    /// A call in a tenant on a host whose tenants share the settings: the values are those of every tenant. The caller repeats
    /// the call in no tenant or in the system scope.
    /// </summary>
    public const string ApplicationWide = "settings.application_wide";

    /// <summary>
    /// A call in no tenant or in the system scope on a host that keeps a store per tenant: the settings are in the tenants'
    /// stores, and the caller repeats the call in the tenant.
    /// </summary>
    public const string TenantRequired = "settings.tenant_required";
}
