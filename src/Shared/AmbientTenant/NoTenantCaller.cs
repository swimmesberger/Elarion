using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.MultiTenancy;

namespace Elarion.AmbientTenant;

/// <summary>
/// What a caller in no tenant may see and change with the operations of a battery (ADR-0326), compiled into each package that
/// has such operations: nothing, until they hold the permission its module has for people who work for the whole application.
/// </summary>
/// <remarks>
/// A person whose sign-in names no tenant, or two, is in no tenant as well, and nothing tells them from an operator of the
/// whole application but this permission. The contracts an application calls from its code (<c>IJobs</c>, <c>IWorkflows</c>)
/// do not ask for it: their callers are the application, and its background work is in no tenant.
/// </remarks>
internal static class NoTenantCaller {
    /// <summary>
    /// Whether the scope of <paramref name="services"/> is in no tenant, in a host with tenants. The system scope is not: code
    /// declares it. A host without tenants has no <see cref="ITenantContext"/> and is never asked for a tenant.
    /// </summary>
    public static bool IsIn(IServiceProvider services) {
        return services.GetService(typeof(ITenantContext)) is ITenantContext { IsSystemScope: false, TenantId: null };
    }

    /// <summary>
    /// Whether the caller may see and change what is every tenant's, as far as the tenant decides it: they are in a tenant, in
    /// the system scope or in a host without tenants, or they hold <paramref name="permission"/>.
    /// </summary>
    public static bool IsAllowed(IServiceProvider services, string permission) {
        // An authorizer of an application's own may come without a checker, and then nobody is known to hold it.
        return !IsIn(services)
               || (services.GetService(typeof(IPermissionChecker)) is IPermissionChecker permissions && permissions.Holds(permission));
    }

    /// <summary>
    /// The refusal of a caller who is not <see cref="IsAllowed"/>; <see langword="null"/> for one who is.
    /// </summary>
    /// <param name="services">The services of the caller's scope.</param>
    /// <param name="permission">The permission for people who work for the whole application, such as <c>jobs.allTenants</c>.</param>
    /// <param name="what">What the caller may not do, to go on after "the caller may not".</param>
    /// <param name="code">The module's code for a call that needs a tenant, such as <c>jobs.tenant_required</c>.</param>
    public static AppError? Refuse(IServiceProvider services, string permission, string what, string code) {
        return IsAllowed(services, permission)
            ? null
            : AppError.Forbidden(
                $"The call is in no tenant, and the caller may not {what}. Repeat it in a tenant, or have the permission {permission} granted.",
                code);
    }
}
