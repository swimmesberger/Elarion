namespace Elarion.AppPasswords;

/// <summary>
/// A service account: a principal that is not a person, for a machine that calls the application as itself (ADR-0256).
/// It signs in only with an app password it owns.
/// </summary>
public sealed record ServiceAccount {
    /// <summary>The id Elarion assigned (a version 7 GUID); as text, the <c>ICurrentUser.UserId</c> of its requests.</summary>
    public required Guid Id { get; init; }

    /// <summary>The name an administrator recognises, unique among service accounts without regard to case.</summary>
    public required string Name { get; init; }

    /// <summary>What it is for and who runs it; null when nothing was given.</summary>
    public string? Description { get; init; }

    /// <summary>The roles it holds, which the host grants permissions to as it does for people.</summary>
    public IReadOnlyList<string> Roles { get; init; } = [];

    /// <summary>The permissions it holds beside those its roles give (ADR-0328).</summary>
    public IReadOnlyList<string> Permissions { get; init; } = [];

    /// <summary>
    /// Whether it signs in with app passwords. One that refuses them gets none, and none it still owns is accepted (ADR-0328).
    /// </summary>
    public bool AllowsAppPasswords { get; init; } = true;

    /// <summary>
    /// Counts the changes, from 1. Name it in an update to have that refused when somebody changed the account since.
    /// </summary>
    public long Version { get; init; } = 1;

    /// <summary>When it was created.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>
    /// When it was disabled; null while it is enabled. Every app password of a disabled service account is refused, and
    /// works again once the account is enabled.
    /// </summary>
    public DateTimeOffset? DisabledAt { get; init; }
}

/// <summary>What an administrator sets on a service account: its name, its description and what it may do.</summary>
/// <remarks>
/// Roles and permissions let the account do something, so guard the handler that takes them like one that assigns roles to
/// people. An update replaces every value here: start from the stored account to change one of them.
/// </remarks>
public sealed record ServiceAccountDetails {
    /// <summary>The longest name: 200 characters.</summary>
    public const int MaxNameLength = 200;

    /// <summary>The longest description: 1000 characters.</summary>
    public const int MaxDescriptionLength = 1000;

    /// <summary>The longest role name: 200 characters.</summary>
    public const int MaxRoleLength = 200;

    /// <summary>The most roles one service account holds: 100.</summary>
    public const int MaxRoles = 100;

    /// <summary>The longest permission name: 200 characters.</summary>
    public const int MaxPermissionLength = 200;

    /// <summary>The most permissions one service account holds beside those of its roles: 500.</summary>
    public const int MaxPermissions = 500;

    /// <summary>The name, unique among service accounts without regard to case, 1 to <see cref="MaxNameLength"/> characters.</summary>
    public required string Name { get; init; }

    /// <summary>What it is for and who runs it, at most <see cref="MaxDescriptionLength"/> characters; null for none.</summary>
    public string? Description { get; init; }

    /// <summary>The roles it holds, duplicates dropped; none by default. An account without a role holds only what the host grants every signed-in caller.</summary>
    public IReadOnlyList<string> Roles { get; init; } = [];

    /// <summary>
    /// The permissions it holds beside those its roles give, duplicates dropped; none by default. A caller signed in as the
    /// account holds them as if a role gave them, under the ceiling of the app password it used.
    /// </summary>
    /// <remarks>
    /// Permissions and no permission sets. One that no enabled module declares is kept and gives nothing, because an account
    /// outlives the version of the application that declared it.
    /// </remarks>
    public IReadOnlyList<string> Permissions { get; init; } = [];

    /// <summary>
    /// Whether it signs in with app passwords; true by default. With false none can be created for it, none it still owns is
    /// accepted, and what was opened with one ends.
    /// </summary>
    public bool AllowsAppPasswords { get; init; } = true;

    /// <summary>These details with every value checked and the duplicate roles and permissions dropped.</summary>
    /// <param name="parameterName">The parameter the caller passed them as, for the exception.</param>
    /// <exception cref="ArgumentException">A value is empty where it may not be, or too long.</exception>
    internal ServiceAccountDetails Checked(string parameterName) {
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > MaxNameLength)
            throw new ArgumentException($"A service account name must be 1 to {MaxNameLength} characters.", parameterName);
        if (Description?.Length > MaxDescriptionLength)
            throw new ArgumentException(
                $"A service account description must be at most {MaxDescriptionLength} characters.", parameterName);
        var roles = (Roles ?? []).Distinct(StringComparer.Ordinal).ToArray();
        if (roles.Length > MaxRoles)
            throw new ArgumentException($"A service account holds at most {MaxRoles} roles.", parameterName);
        if (Array.Exists(roles, static role => string.IsNullOrWhiteSpace(role) || role.Length > MaxRoleLength))
            throw new ArgumentException(
                $"A role of a service account must be 1 to {MaxRoleLength} characters.", parameterName);
        var permissions = (Permissions ?? []).Distinct(StringComparer.Ordinal).ToArray();
        if (permissions.Length > MaxPermissions)
            throw new ArgumentException($"A service account holds at most {MaxPermissions} permissions.", parameterName);
        if (Array.Exists(permissions,
                static permission => string.IsNullOrWhiteSpace(permission) || permission.Length > MaxPermissionLength))
            throw new ArgumentException(
                $"A permission of a service account must be 1 to {MaxPermissionLength} characters.", parameterName);
        return this with { Roles = roles, Permissions = permissions };
    }
}

/// <summary>The stable codes of the <c>AppError</c>s about service accounts (ADR-0256).</summary>
public static class ServiceAccountErrorCodes {
    /// <summary>No service account has that id; a not-found. Creating an app password for it fails with this code too.</summary>
    public const string NotFound = "service_account.not_found";

    /// <summary>Another service account has that name, ignoring case; a conflict.</summary>
    public const string NameTaken = "service_account.name_taken";

    /// <summary>The account was changed since the version an update names; a conflict. Read it again.</summary>
    public const string Changed = "service_account.changed";

    /// <summary>
    /// The service account refuses app passwords (<see cref="ServiceAccountDetails.AllowsAppPasswords"/>), so none was created
    /// or rotated for it; a business rule.
    /// </summary>
    public const string AppPasswordsRefused = "service_account.app_passwords_refused";
}
