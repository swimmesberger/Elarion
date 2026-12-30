using Elarion.Sql;

// The roles and the permissions are text[] columns, a type only PostgreSQL has.
[assembly: UseElarionSql(Provider = SqlProvider.Npgsql)]

namespace Elarion.AppPasswords.PostgreSql;

/// <summary>
/// One service account (ADR-0256), a row of <c>elarion_service_accounts</c>, which version 3 of the package's migration
/// stream creates. Its app passwords are the rows of <c>elarion_app_passwords</c> with its id.
/// </summary>
[SqlRecord("elarion_service_accounts")]
internal sealed partial record ServiceAccountRow {
    /// <summary>The account's id (Guid v7, assigned by the service).</summary>
    [SqlKey]
    public required Guid Id { get; init; }

    /// <summary>The name, unique without regard to case.</summary>
    public required string Name { get; init; }

    /// <summary>What it is for; null when nothing was given.</summary>
    public string? Description { get; init; }

    /// <summary>The roles it holds.</summary>
    public required IReadOnlyList<string> Roles { get; init; }

    /// <summary>The permissions it holds beside those of its roles (version 5 of the stream).</summary>
    public required IReadOnlyList<string> Permissions { get; init; }

    /// <summary>Whether it signs in with app passwords (version 5 of the stream).</summary>
    public required bool AllowsAppPasswords { get; init; }

    /// <summary>Counts the changes, from 1 (version 6 of the stream).</summary>
    public required long Version { get; init; }

    /// <summary>When it was created.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>When it was disabled; null while it is enabled.</summary>
    public DateTimeOffset? DisabledAt { get; init; }

    /// <summary>The account as the package's callers see it.</summary>
    public ServiceAccount ToAccount() {
        return new ServiceAccount {
            Id = Id, Name = Name, Description = Description, Roles = Roles, Permissions = Permissions,
            AllowsAppPasswords = AllowsAppPasswords, Version = Version, CreatedAt = CreatedAt, DisabledAt = DisabledAt,
        };
    }
}
