using Elarion.Abstractions.Identity;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Stores;

namespace Elarion.MultiTenancy;

/// <summary>
/// The shipped <see cref="ITenantResolver"/>: reads the tenant's id from a claim of the current principal, so it answers the same under
/// HTTP, MCP, gRPC and on a connection.
/// </summary>
/// <remarks>
/// A signed-in principal that carries more than one tenant claim is ambiguous and resolves to <see langword="null"/>: picking the first
/// would make the isolation depend on the order of the claims.
/// </remarks>
/// <param name="user">The current principal.</param>
/// <param name="claim">Which claim carries the tenant's id (<c>TenantStoreOptions.TenantClaim</c>).</param>
public sealed class ClaimsTenantResolver(ICurrentUser user, StoreClaim claim) : ITenantResolver {
    /// <inheritdoc />
    public string? Resolve() {
        string? found = null;
        foreach (var value in user.GetClaimValues(user.IsAuthenticated ? claim.Type : TenancyPermissions.RequestTenantClaim)) {
            if (string.IsNullOrWhiteSpace(value)) continue;
            // A second tenant claim makes the boundary ambiguous; deny rather than pick one by position.
            if (found is not null) return null;

            found = value;
        }

        return found;
    }
}
