using Elarion.Abstractions.Identity;

namespace Elarion.AppPasswords;

/// <summary>What an app password says about the current caller (ADR-0256).</summary>
public static class AppPasswordCurrentUserExtensions {
    /// <summary>
    /// Whether the caller is a service account. A person is not, whichever way they signed in, and neither is an anonymous
    /// caller.
    /// </summary>
    /// <param name="user">The caller.</param>
    /// <example>
    /// <code>
    /// if (user.IsServiceAccount()) return AppError.Forbidden("Only a person may approve a release.");
    /// </code>
    /// </example>
    public static bool IsServiceAccount(this ICurrentUser user) {
        ArgumentNullException.ThrowIfNull(user);
        return user.HasClaim(AppPasswordClaimTypes.PrincipalKind, AppPasswordClaimTypes.ServiceAccountKind);
    }
}
