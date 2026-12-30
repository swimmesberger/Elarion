using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Modules;
using Elarion.Abstractions.Stores;

namespace Elarion.AppPasswords.Operations;

/// <summary>
/// The AppPasswords module (spec 0168): the operations with which an administrator makes service accounts, gives them rights, takes
/// rights away, and stops them, without a new version of the application. A host has them when it names the module
/// (<c>[assembly: OptInModules("AppPasswords")]</c>, ADR-0317); each operation requires the permission of its own name, which no role
/// holds until the host grants it, alone or through the sets <c>appPasswords:read</c> and <c>appPasswords:operate</c>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Nobody gives an account a right that they do not hold themselves.</b> A permission that a call adds is one its caller holds, and a
/// role one they have; what the account has already stays, and anybody who may change it can take a right away. The rule binds these
/// operations and not the application's own code (<see cref="IServiceAccounts"/>). An account keeps a right after the person who gave it
/// lost it.
/// </para>
/// <para>
/// The operations are on the operation wire, over connections and on MCP, and never an agent's own tool. Service accounts are the
/// application's, so in a host with several stores they answer a call in the application's own store only (ADR-0327).
/// </para>
/// <para>Without the module there are no operations and no permissions for them, and code manages the accounts all the same.</para>
/// </remarks>
/// <example>
/// <code>
/// [assembly: OptInModules("AppPasswords")]
///
/// builder.AddElarion(elarion =&gt; elarion.UseAuthorization(grants =&gt; grants
///     .Grant("support", ElarionPermissionSets.AppPasswords.Read)
///     .Grant("administrator", ElarionPermissionSets.AppPasswords.Operate)));
/// </code>
/// </example>
[AppModule("AppPasswords", OptIn = true)]
[PermissionSet("read", "Look at service accounts",
    Description = "List the service accounts and see what each may do and why. Changes nothing.",
    Permissions = [AppPasswordsModule.List, AppPasswordsModule.Get, AppPasswordsModule.ListPermissions])]
[PermissionSet("operate", "Manage service accounts",
    Description = "Make service accounts, give them rights that you hold yourself, take rights away, disable, enable and delete them. Each change is recorded.",
    Permissions = [
        AppPasswordsModule.List, AppPasswordsModule.Get, AppPasswordsModule.ListPermissions, AppPasswordsModule.Create,
        AppPasswordsModule.Update, AppPasswordsModule.Disable, AppPasswordsModule.Enable, AppPasswordsModule.Delete
    ])]
public static partial class AppPasswordsModule {
    /// <summary>The operation <c>serviceAccounts.list</c>, and its permission.</summary>
    public const string List = "serviceAccounts.list";

    /// <summary>The operation <c>serviceAccounts.get</c>, and its permission.</summary>
    public const string Get = "serviceAccounts.get";

    /// <summary>The operation <c>serviceAccounts.create</c>, and its permission.</summary>
    public const string Create = "serviceAccounts.create";

    /// <summary>The operation <c>serviceAccounts.update</c>, and its permission.</summary>
    public const string Update = "serviceAccounts.update";

    /// <summary>The operation <c>serviceAccounts.disable</c>, and its permission.</summary>
    public const string Disable = "serviceAccounts.disable";

    /// <summary>The operation <c>serviceAccounts.enable</c>, and its permission.</summary>
    public const string Enable = "serviceAccounts.enable";

    /// <summary>The operation <c>serviceAccounts.delete</c>, and its permission.</summary>
    public const string Delete = "serviceAccounts.delete";

    /// <summary>The operation <c>serviceAccounts.permissions.list</c>, and its permission.</summary>
    public const string ListPermissions = "serviceAccounts.permissions.list";

    /// <summary>The resource an audit record of a change names, with the account's id as its id.</summary>
    public const string Resource = "serviceAccounts";

    internal const OperationTransports Transports = OperationTransports.Rpc | OperationTransports.Connection | OperationTransports.Mcp;

    // The accounts are the application's: whoever works in one of several stores, or in none, does not manage them.
    internal static AppError? Refuse(IServiceProvider services) {
        return StoreScope.In(services).Kind is StoreScopeKind.Only or StoreScopeKind.Own
            ? null
            : AppError.Forbidden("The service accounts are managed by the people who run the whole application.",
                ServiceAccountOperationErrors.OwnStoreRequired);
    }
}

/// <summary>The codes of the errors the module's operations answer, beside those of <see cref="ServiceAccountErrorCodes"/>.</summary>
public static class ServiceAccountOperationErrors {
    /// <summary>The caller does not hold a permission or a role that the call adds to the account. The message names each.</summary>
    public const string RightNotHeld = "service_account.right_not_held";

    /// <summary>The application declares no permission of the name that the call adds.</summary>
    public const string UnknownPermission = "service_account.unknown_permission";

    /// <summary>A value is empty where it may not be, or too long.</summary>
    public const string InvalidRequest = "service_account.invalid_request";

    /// <summary>
    /// The host keeps several stores, and the call is not in the application's own, where the service accounts are.
    /// </summary>
    public const string OwnStoreRequired = "service_account.own_store_required";
}
