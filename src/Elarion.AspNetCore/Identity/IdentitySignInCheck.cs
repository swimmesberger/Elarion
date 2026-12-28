using System.Security.Claims;
using Elarion.Abstractions.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.AspNetCore.Identity;

/// <summary>
/// The sign-in check of ASP.NET Core Identity (spec 0141, FR-014): a person who is missing, locked out, refused by
/// <see cref="SignInManager{TUser}.CanSignInAsync"/> or by the application's own rule signs in no longer. One who lost a role that
/// Identity gave them would sign in as somebody else, and so does one whose security stamp changed, for example with the password.
/// </summary>
/// <remarks>
/// It knows a person by the identity that <see cref="UserClaimsPrincipalFactory{TUser}"/> made, whoever added claims to it. An app
/// password of the person is not compared with the stamp: it signs in as before when the password changed.
/// </remarks>
/// <typeparam name="TUser">The Identity user type.</typeparam>
internal sealed class IdentitySignInCheck<TUser>(UserManager<TUser> users, IEnumerable<IdentitySignInRule<TUser>> rules,
    IServiceProvider services, IdentityRoleLookup? roles = null) : ISignInCheck where TUser : class {
    // AppPasswordClaimTypes.Id of Elarion.AppPasswords, which this package does not need for anything else.
    internal const string AppPasswordIdClaimType = "elarion:app_password_id";

    /// <inheritdoc />
    public async ValueTask<IReadOnlyCollection<ClaimsPrincipal>> FindEndedAsync(IReadOnlyList<ClaimsPrincipal> principals,
        CancellationToken cancellationToken) {
        var claimTypes = users.Options.ClaimsIdentity;
        var people = new Dictionary<string, List<(ClaimsPrincipal Principal, ClaimsIdentity Identity)>>(StringComparer.Ordinal);
        foreach (var principal in principals) {
            var identity = principal.Identities.FirstOrDefault(static each =>
                each.AuthenticationType == IdentityConstants.ApplicationScheme);
            if (identity?.FindFirst(claimTypes.UserIdClaimType)?.Value is not { } id) continue;
            if (!people.TryGetValue(id, out var signedIn)) people.Add(id, signedIn = []);
            signedIn.Add((principal, identity));
        }

        var ended = new List<ClaimsPrincipal>();
        foreach (var (id, signedIn) in people) {
            cancellationToken.ThrowIfCancellationRequested();
            // The stores have no read of many. What a person has open is judged with one read of the person.
            var user = await users.FindByIdAsync(id).ConfigureAwait(false);
            if (user is null || !await MaySignInAsync(user).ConfigureAwait(false)) {
                ended.AddRange(signedIn.Select(static each => each.Principal));
                continue;
            }

            var stamp = users.SupportsUserSecurityStamp ? await users.GetSecurityStampAsync(user).ConfigureAwait(false) : null;
            var lost = await FindLostRolesAsync(user, signedIn.Select(static each => each.Identity)).ConfigureAwait(false);
            foreach (var (principal, identity) in signedIn)
                if (lost.Exists(role => identity.HasClaim(claimTypes.RoleClaimType, role))
                    || (stamp is not null && !principal.HasClaim(static claim => claim.Type == AppPasswordIdClaimType)
                        && identity.FindFirst(claimTypes.SecurityStampClaimType)?.Value != stamp))
                    ended.Add(principal);
        }

        return ended;
    }

    private async ValueTask<bool> MaySignInAsync(TUser user) {
        if (users.SupportsUserLockout && await users.IsLockedOutAsync(user).ConfigureAwait(false)) return false;
        if (services.GetService<SignInManager<TUser>>() is { } signIn && !await signIn.CanSignInAsync(user).ConfigureAwait(false)) return false;
        foreach (var rule in rules)
            if (!await rule.CanSignIn(user, services).ConfigureAwait(false)) return false;
        return true;
    }

    // A role that Identity does not store came from the application, a claims transformation for example, and Identity cannot say
    // that it was lost.
    private async ValueTask<List<string>> FindLostRolesAsync(TUser user, IEnumerable<ClaimsIdentity> identities) {
        if (roles is null || !users.SupportsUserRole) return [];
        var had = identities.SelectMany(identity => identity.FindAll(users.Options.ClaimsIdentity.RoleClaimType))
            .Select(static claim => claim.Value).ToHashSet(StringComparer.Ordinal);
        if (had.Count == 0) return [];
        had.ExceptWith(await users.GetRolesAsync(user).ConfigureAwait(false));
        var lost = new List<string>();
        foreach (var role in had)
            if (await roles.Exists(services, role).ConfigureAwait(false)) lost.Add(role);
        return lost;
    }
}

/// <summary>The application's own rule for who may sign in.</summary>
internal sealed record IdentitySignInRule<TUser>(Func<TUser, IServiceProvider, ValueTask<bool>> CanSignIn) where TUser : class;

/// <summary>Whether Identity stores a role, through the <see cref="RoleManager{TRole}"/> of the host.</summary>
internal sealed record IdentityRoleLookup(Func<IServiceProvider, string, Task<bool>> Exists);
