using Elarion.Abstractions.Identity;

namespace Elarion.AppPasswords;

/// <summary>What an app password says about the current caller (ADR-0256, ADR-0266).</summary>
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

    /// <summary>
    /// What made the request for the caller, such as an agent session, when the app password it used names a holder
    /// (ADR-0266); null otherwise, also for a caller of another scheme. Record it beside the user id; decide nothing by it
    /// that the scope of the app password should decide.
    /// </summary>
    /// <param name="user">The caller.</param>
    /// <example>
    /// <code>
    /// var holder = user.GetAppPasswordHolder();
    /// release.PublishedBy = user.UserId;                  // the person
    /// release.PublishedVia = holder is null ? null : $"{holder.Kind}:{holder.Id}";   // agent-session:8f3a
    /// </code>
    /// </example>
    public static AppPasswordHolder? GetAppPasswordHolder(this ICurrentUser user) {
        ArgumentNullException.ThrowIfNull(user);
        var kind = user.GetClaimValues(AppPasswordClaimTypes.HolderKind).FirstOrDefault();
        var id = user.GetClaimValues(AppPasswordClaimTypes.HolderId).FirstOrDefault();
        return AppPasswordHolder.TryCreate(kind, id, out var holder) ? holder : null;
    }
}
