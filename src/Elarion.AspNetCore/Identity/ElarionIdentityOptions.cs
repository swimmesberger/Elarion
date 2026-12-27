using Elarion.Abstractions.Authorization;
using Elarion.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.AspNetCore.Identity;

/// <summary>
/// Options for <see cref="ElarionAspNetIdentityServiceCollectionExtensions.AddElarionIdentity{TUser, TRole}"/>, and for the
/// overload of <c>Elarion.AspNetCore.Identity</c> that adds the EF Core stores.
/// </summary>
public sealed class ElarionIdentityOptions {
    /// <summary>Whether to register Identity's default token providers (for password reset, 2FA, etc.). Defaults to <c>true</c>.</summary>
    public bool AddDefaultTokenProviders { get; set; } = true;

    /// <summary>Authorization options forwarded to <c>AddElarionAuthorization</c> (e.g. the permission claim type).</summary>
    public AuthorizationOptions Authorization { get; set; } = new();

    /// <summary>Optional override of the current-user claim mapping (defaults to the Identity claim types).</summary>
    public Action<ClaimsCurrentUserOptions>? ConfigureCurrentUser { get; set; }
}
