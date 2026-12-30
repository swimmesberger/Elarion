using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Modules;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Stores;

namespace Elarion.Sql.Tenancy.Operations;

/// <summary>
/// The Tenants module (ADR-0327): the operations with which the people who run the whole application see its tenants, create one, suspend
/// it, let it back in and bring its store up to date. A host has it when it names it (<c>[assembly: OptInModules("Tenants")]</c>).
/// </summary>
/// <remarks>
/// <para>
/// Each operation requires the permission of its own name, alone or through the sets <c>tenants:read</c> and <c>tenants:operate</c>, and
/// answers only a call in the application's own store: a caller in no tenant who holds
/// <see cref="TenancyPermissions.WholeApplication"/>. An administrator of a tenant who holds every permission is refused.
/// </para>
/// <para>
/// No operation erases a tenant or answers its data: both are for code and for the person at the server
/// (<see cref="ITenantStores.EraseAsync"/>, <see cref="ITenantStores.ExportAsync"/>).
/// </para>
/// <para>They are on the operation wire, over connections and on MCP, and never an agent's own tool.</para>
/// </remarks>
/// <example>
/// <code>
/// [assembly: OptInModules("Tenants")]
///
/// elarion.UseAuthorization(grants =&gt; grants
///     .Grant("operator", TenancyPermissions.WholeApplication, ElarionPermissionSets.Tenants.Operate));
/// </code>
/// </example>
[AppModule("Tenants", OptIn = true)]
[PermissionSet("read", "Look at the tenants",
    Description = "See the tenants of the application with their state. Changes nothing.",
    Permissions = [TenantsModule.List])]
[PermissionSet("operate", "Manage the tenants",
    Description = "See the tenants, create one, suspend it, let it back in and bring its store up to date. Each change is recorded.",
    Permissions = [TenantsModule.List, TenantsModule.Create, TenantsModule.Suspend, TenantsModule.Activate, TenantsModule.Migrate])]
public static partial class TenantsModule {
    /// <summary>The operation <c>tenants.list</c>, and its permission: the tenants with their state.</summary>
    public const string List = "tenants.list";

    /// <summary>The operation <c>tenants.create</c>, and its permission: makes a tenant and its store.</summary>
    public const string Create = "tenants.create";

    /// <summary>The operation <c>tenants.suspend</c>, and its permission: stops serving a tenant and keeps its data.</summary>
    public const string Suspend = "tenants.suspend";

    /// <summary>The operation <c>tenants.activate</c>, and its permission: serves a suspended tenant again.</summary>
    public const string Activate = "tenants.activate";

    /// <summary>The operation <c>tenants.migrate</c>, and its permission: runs the migration plan on a tenant's store.</summary>
    public const string Migrate = "tenants.migrate";

    /// <summary>The resource an audit record of a change names, with the tenant's id as its id.</summary>
    public const string Resource = "tenants";

    internal const OperationTransports Transports = OperationTransports.Rpc | OperationTransports.Connection | OperationTransports.Mcp;

    internal const int MaxNameLength = 200;

    internal static AppError? Refuse(IServiceProvider services) {
        return StoreScope.In(services).Kind == StoreScopeKind.Own
            ? null
            : AppError.Forbidden("The tenants are managed by the people who run the whole application, outside every tenant.",
                TenantsErrors.WholeApplicationRequired);
    }
}

/// <summary>The codes of the errors the Tenants module's operations answer.</summary>
public static class TenantsErrors {
    /// <summary>
    /// The call is in a tenant, or its caller does not hold <see cref="TenancyPermissions.WholeApplication"/>.
    /// </summary>
    public const string WholeApplicationRequired = "tenants.whole_application_required";

    /// <summary>The application has no tenant of the id.</summary>
    public const string NotFound = "tenants.not_found";

    /// <summary>The id is no valid one (<see cref="TenantIds"/>), or the name is too long.</summary>
    public const string InvalidRequest = "tenants.invalid_request";

    /// <summary>The id is taken, also by an erased tenant: an id is never given out twice.</summary>
    public const string Exists = "tenants.exists";

    /// <summary>The tenant's state does not allow the change: only an active tenant is suspended, and only a suspended one activated.</summary>
    public const string WrongState = "tenants.wrong_state";
}
