using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Authorization;

/// <summary>
/// The registered <see cref="IPermissionChecker"/>: the host's checker, or the default, cut to the caller's
/// <see cref="PermissionCeiling"/> (ADR-0237). A checker that grants more than the grants and claims (a support session)
/// still grants nothing the ceiling does not name, and the gate, <c>[VisibleWith]</c>, the client snapshot and handler
/// code all ask this one.
/// </summary>
/// <param name="inner">The checker the host registered, or <see cref="ClaimsPermissionChecker"/>.</param>
/// <param name="user">The current principal, whose ceiling claims cut the answer.</param>
/// <param name="grants">The host's grants, which expand a permission set the ceiling names.</param>
internal sealed class CeilingPermissionChecker(IPermissionChecker inner, ICurrentUser user, IPermissionGrants? grants)
    : IPermissionChecker {
    /// <summary>The key the checker the host registered moves to, so this one can wrap it.</summary>
    internal static readonly object InnerKey = new();

    /// <inheritdoc />
    public bool Holds(string permission) {
        return inner.Holds(permission) && PermissionCeiling.Admits(user, grants, permission);
    }

    /// <summary>
    /// <paramref name="checker"/> cut to the ceiling, or <paramref name="checker"/> itself when it already is: the
    /// authorizer applies the ceiling whichever checker it was given, so a checker registered after the core
    /// registration cannot widen the gate.
    /// </summary>
    internal static IPermissionChecker Over(IPermissionChecker checker, ICurrentUser user, IPermissionGrants? grants) {
        return checker is CeilingPermissionChecker ? checker : new CeilingPermissionChecker(checker, user, grants);
    }

    /// <summary>
    /// Moves the effective <see cref="IPermissionChecker"/> registration to <see cref="InnerKey"/> and registers this
    /// checker over it, once. The keyed registration keeps the original type, factory or instance, so the container
    /// activates the host's checker exactly as before and no reflection is added.
    /// </summary>
    internal static void Register(IServiceCollection services) {
        foreach (var descriptor in services)
            if (descriptor.IsKeyedService && descriptor.ServiceType == typeof(IPermissionChecker)
                                          && ReferenceEquals(descriptor.ServiceKey, InnerKey))
                return;

        ServiceDescriptor? effective = null;
        foreach (var descriptor in services)
            if (descriptor.ServiceType == typeof(IPermissionChecker) && !descriptor.IsKeyedService)
                effective = descriptor;
        if (effective is null) return;

        services.Remove(effective);
        services.Add(AsInner(effective));
        services.AddScoped<IPermissionChecker>(static sp => new CeilingPermissionChecker(
            sp.GetRequiredKeyedService<IPermissionChecker>(InnerKey),
            sp.GetRequiredService<ICurrentUser>(),
            sp.GetService<IPermissionGrants>()));
    }

    private static ServiceDescriptor AsInner(ServiceDescriptor descriptor) {
        if (descriptor.ImplementationInstance is { } instance)
            return new ServiceDescriptor(typeof(IPermissionChecker), InnerKey, instance);
        if (descriptor.ImplementationFactory is { } factory)
            return new ServiceDescriptor(typeof(IPermissionChecker), InnerKey, (sp, _) => factory(sp), descriptor.Lifetime);
        return new ServiceDescriptor(typeof(IPermissionChecker), InnerKey, descriptor.ImplementationType!,
            descriptor.Lifetime);
    }
}
