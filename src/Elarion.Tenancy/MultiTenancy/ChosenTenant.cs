using System.Security.Claims;
using System.Security.Cryptography;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.MultiTenancy;

namespace Elarion.MultiTenancy;

/// <summary>
/// Marks the principal of a caller who works for the whole application and named the tenant with the request
/// (<see cref="TenancyPermissions.WholeApplication"/>). Such a principal gets the tenant's claim, as one that signed in to the tenant has, and
/// this tells the two apart. One per host.
/// </summary>
/// <remarks>
/// The mark is a random value of the process, so no token, cookie of another process or claim of an account can bring one. Where it is
/// missing the caller counts as one of the tenant's people.
/// </remarks>
public sealed class ChosenTenant {
    private const string ClaimType = "elarion:chosen-tenant";

    private readonly string _mark = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

    /// <summary>The claim to add beside the tenant's, once the caller was found to work for the whole application.</summary>
    public Claim CreateClaim() => new(ClaimType, _mark);

    /// <summary>Whether <paramref name="user"/> chose the tenant they are in.</summary>
    /// <param name="user">The caller.</param>
    public bool IsOf(ICurrentUser user) {
        ArgumentNullException.ThrowIfNull(user);
        return user.IsAuthenticated && user.HasClaim(ClaimType, _mark);
    }
}
