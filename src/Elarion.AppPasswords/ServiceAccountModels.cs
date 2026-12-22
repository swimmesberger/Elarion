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

    /// <summary>When it was created.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>
    /// When it was disabled; null while it is enabled. Every app password of a disabled service account is refused, and
    /// works again once the account is enabled.
    /// </summary>
    public DateTimeOffset? DisabledAt { get; init; }
}

/// <summary>What an administrator sets on a service account: its name, its description and its roles.</summary>
/// <remarks>
/// Roles grant what the host grants them, so guard the handler that takes them like one that assigns roles to people.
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

    /// <summary>The name, unique among service accounts without regard to case, 1 to <see cref="MaxNameLength"/> characters.</summary>
    public required string Name { get; init; }

    /// <summary>What it is for and who runs it, at most <see cref="MaxDescriptionLength"/> characters; null for none.</summary>
    public string? Description { get; init; }

    /// <summary>The roles it holds, duplicates dropped; none by default. An account without a role holds only what the host grants every signed-in caller.</summary>
    public IReadOnlyList<string> Roles { get; init; } = [];

    /// <summary>These details with every value checked and the duplicate roles dropped.</summary>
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
        return this with { Roles = roles };
    }
}

/// <summary>The stable codes of the <c>AppError</c>s about service accounts (ADR-0256).</summary>
public static class ServiceAccountErrorCodes {
    /// <summary>No service account has that id; a not-found. Creating an app password for it fails with this code too.</summary>
    public const string NotFound = "service_account.not_found";

    /// <summary>Another service account has that name, ignoring case; a conflict.</summary>
    public const string NameTaken = "service_account.name_taken";
}
