using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Stores;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.MultiTenancy;

/// <summary>Whether the scope's caller holds <see cref="TenancyPermissions.WholeApplication"/>.</summary>
internal sealed class WholeApplicationCaller(IServiceProvider services) {
    public bool IsOne =>
        services.GetService<ICurrentUser>() is { } user && TenancyPermissions.WorksForWholeApplication(
            user, services.GetRequiredService<StoreClaim>().Type, services.GetService<AuthorizationOptions>(),
            services.GetService<IPermissionGrants>());

    /// <summary>Whether the caller is in a tenant only because they named it with the request.</summary>
    public bool ChoseTheTenant =>
        services.GetService<ICurrentUser>() is { } user && services.GetRequiredService<ChosenTenant>().IsOf(user);
}
