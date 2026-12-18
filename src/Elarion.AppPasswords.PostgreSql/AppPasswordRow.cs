using Elarion.Sql;

namespace Elarion.AppPasswords.PostgreSql;

/// <summary>
/// One app password, a row of <c>elarion_app_passwords</c>, the table the package's migration stream creates
/// (ADR-0145). The secret is never stored: <see cref="Hash"/> is its SHA-256, unique, which is how every authenticated
/// request finds its credential.
/// </summary>
[SqlRecord("elarion_app_passwords")]
internal sealed partial record AppPasswordRow {
    /// <summary>The password's id (Guid v7, assigned by the service).</summary>
    [SqlKey]
    public required Guid Id { get; init; }

    /// <summary>The owning user's id.</summary>
    public required string UserId { get; init; }

    /// <summary>The name the user gave the password ("iPhone").</summary>
    public required string Name { get; init; }

    /// <summary>The scope, in the form <see cref="AppPasswordScope.Value"/> writes.</summary>
    public required string Scope { get; init; }

    /// <summary>The SHA-256 of the secret, lower-case hex.</summary>
    public required string Hash { get; init; }

    /// <summary>When the password was issued.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>When the password last authenticated, written at most once per throttle interval.</summary>
    public DateTimeOffset? LastUsedAt { get; init; }

    /// <summary>When the password stops working; null when it does not expire (version 2 of the stream).</summary>
    public DateTimeOffset? ExpiresAt { get; init; }
}
