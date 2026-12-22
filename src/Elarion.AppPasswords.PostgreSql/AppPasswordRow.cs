using Elarion.Sql;

namespace Elarion.AppPasswords.PostgreSql;

/// <summary>
/// One app password, a row of <c>elarion_app_passwords</c>, the table the package's migration stream creates
/// (ADR-0145). The secret is never stored: <see cref="Hash"/> is its SHA-256, unique, which is how every authenticated
/// request finds its credential. Exactly one of <see cref="UserId"/> and <see cref="ServiceAccountId"/> is set.
/// </summary>
[SqlRecord("elarion_app_passwords")]
internal sealed partial record AppPasswordRow {
    /// <summary>The password's id (Guid v7, assigned by the service).</summary>
    [SqlKey]
    public required Guid Id { get; init; }

    /// <summary>The owning person's user id; null when a service account owns it.</summary>
    public string? UserId { get; init; }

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

    /// <summary>The owning service account; null when a person owns it (version 3 of the stream).</summary>
    public Guid? ServiceAccountId { get; init; }

    /// <summary>When a rotation replaced it; null for a current one (version 3 of the stream).</summary>
    public DateTimeOffset? ReplacedAt { get; init; }

    /// <summary>The current app password that stands in its place; null for a current one (version 3 of the stream).</summary>
    public Guid? ReplacedById { get; init; }

    /// <summary>The owner the row names.</summary>
    public AppPasswordOwner GetOwner() {
        return ServiceAccountId is { } account
            ? AppPasswordOwner.ServiceAccount(account)
            : AppPasswordOwner.User(UserId!);
    }

    /// <summary>The row of <paramref name="record"/>.</summary>
    public static AppPasswordRow From(AppPasswordRecord record) {
        var ofPerson = record.PrincipalKind == AppPasswordPrincipalKind.User;
        return new AppPasswordRow {
            Id = record.Id,
            UserId = ofPerson ? record.UserId : null,
            ServiceAccountId = ofPerson ? null : Guid.Parse(record.UserId),
            Name = record.Name,
            Scope = record.Scope.Value,
            Hash = record.Hash,
            CreatedAt = record.CreatedAt,
            LastUsedAt = record.LastUsedAt,
            ExpiresAt = record.ExpiresAt,
            ReplacedAt = record.ReplacedAt,
            ReplacedById = record.ReplacedById,
        };
    }

    /// <summary>The app password the row stores, with its scope already read.</summary>
    public AppPasswordRecord ToRecord(AppPasswordScope scope) {
        var owner = GetOwner();
        return new AppPasswordRecord {
            Id = Id,
            UserId = owner.Id,
            PrincipalKind = owner.Kind,
            Name = Name,
            Scope = scope,
            Hash = Hash,
            CreatedAt = CreatedAt,
            LastUsedAt = LastUsedAt,
            ExpiresAt = ExpiresAt,
            ReplacedAt = ReplacedAt,
            ReplacedById = ReplacedById,
        };
    }

    /// <summary>The app password as listed.</summary>
    public AppPasswordInfo ToInfo() {
        return ToRecord(AppPasswordScope.Parse(Scope)).ToInfo();
    }
}
