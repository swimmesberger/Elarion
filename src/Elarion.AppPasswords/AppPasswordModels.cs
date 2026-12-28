namespace Elarion.AppPasswords;

/// <summary>An app password as listed: everything but the secret, which is never readable after it was issued.</summary>
public sealed record AppPasswordInfo {
    /// <summary>The app password's id (a version 7 GUID).</summary>
    public required Guid Id { get; init; }

    /// <summary>The id of its owner, the user or the service account, as <c>ICurrentUser.UserId</c>.</summary>
    public required string UserId { get; init; }

    /// <summary>Whether its owner is a person or a service account.</summary>
    public AppPasswordPrincipalKind PrincipalKind { get; init; }

    /// <summary>What uses it for its owner; null when the application named nothing.</summary>
    public AppPasswordHolder? Holder { get; init; }

    /// <summary>The name the user gave it, such as <c>iPhone</c>.</summary>
    public required string Name { get; init; }

    /// <summary>What it may be used for.</summary>
    public required AppPasswordScope Scope { get; init; }

    /// <summary>When it was created.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>When it was last used, to within <see cref="AppPasswordOptions.LastUseInterval"/>; null when never.</summary>
    public DateTimeOffset? LastUsedAt { get; init; }

    /// <summary>
    /// When it stops working; null when it works until it is revoked. For a replaced one, the end of the overlap. An expired
    /// password stays listed until it is revoked or its owner gets another app password.
    /// </summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>When a rotation replaced it (ADR-0256); null for one that was not replaced.</summary>
    public DateTimeOffset? ReplacedAt { get; init; }

    /// <summary>
    /// The app password that stands in its place now; null for one that was not replaced. After several rotations every
    /// replaced one names the latest.
    /// </summary>
    public Guid? ReplacedById { get; init; }

    /// <summary>Its owner, to pass back to <see cref="IAppPasswords"/>.</summary>
    /// <returns>The person or the service account.</returns>
    public AppPasswordOwner GetOwner() {
        return AppPasswordOwner.Of(PrincipalKind, UserId);
    }
}

/// <summary>The optional settings of a new app password, given to <see cref="IAppPasswords.CreateAsync(AppPasswordOwner, string, AppPasswordScope, AppPasswordCreateOptions?, CancellationToken)"/>.</summary>
public sealed record AppPasswordCreateOptions {
    /// <summary>
    /// When the password stops working, after now; null (the default) for a password that works until it is revoked.
    /// Verification refuses it from then on, whatever its scope (spec 0081).
    /// </summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>
    /// What will use the app password for its owner, such as an agent session (ADR-0266); null (the default) for the owner
    /// themself. It can not be changed later, a rotation carries it over, and it grants nothing. One with a holder counts
    /// against <see cref="AppPasswordOptions.MaxHeldPerUser"/>.
    /// </summary>
    public AppPasswordHolder? Holder { get; init; }
}

/// <summary>The optional settings of a rotation, given to <see cref="IAppPasswords.RotateAsync(AppPasswordOwner, Guid, AppPasswordRotateOptions?, CancellationToken)"/>.</summary>
public sealed record AppPasswordRotateOptions {
    /// <summary>
    /// How long the replaced app password keeps working, at most <see cref="AppPasswordOptions.MaxRotationOverlap"/>; null
    /// (the default) for <see cref="AppPasswordOptions.RotationOverlap"/>. <see cref="TimeSpan.Zero"/> ends it at once,
    /// with every one it replaced itself: the choice after a leak.
    /// </summary>
    public TimeSpan? Overlap { get; init; }

    /// <summary>
    /// When the successor stops working, after now; null (the default) for the lifetime the replaced app password was
    /// created with, counted from now, or no expiry when it had none.
    /// </summary>
    public DateTimeOffset? ExpiresAt { get; init; }
}

/// <summary>Which app passwords <see cref="IAppPasswords.ListAllAsync"/> returns, page by page.</summary>
public sealed record AppPasswordQuery {
    /// <summary>The largest <see cref="Limit"/>: 1000.</summary>
    public const int MaxLimit = 1000;

    /// <summary>Only those of people, or only those of service accounts; null (the default) for both.</summary>
    public AppPasswordPrincipalKind? PrincipalKind { get; init; }

    /// <summary>Only those with this holder, whoever owns them; null (the default) for all.</summary>
    public AppPasswordHolder? Holder { get; init; }

    /// <summary>
    /// Only those whose holder has this <see cref="AppPasswordHolder.Kind"/>, such as <c>agent-session</c>; null (the
    /// default) for all.
    /// </summary>
    public string? HolderKind { get; init; }

    /// <summary>
    /// The <see cref="AppPasswordInfo.Id"/> of the last app password of the page before; null (the default) for the first
    /// page.
    /// </summary>
    public Guid? After { get; init; }

    /// <summary>How many to return, 1 to <see cref="MaxLimit"/>. Default 100. A shorter page is the last one.</summary>
    public int Limit { get; init; } = 100;
}

/// <summary>
/// A newly created app password with its secret. The secret is in this value only: show it to the user once, and do
/// not log or store it.
/// </summary>
public sealed record AppPasswordIssued {
    /// <summary>The app password as it will be listed.</summary>
    public required AppPasswordInfo Password { get; init; }

    /// <summary>
    /// The secret: the configured prefix, 256 random bits as base64url without padding, and a checksum of both
    /// (<see cref="AppPasswordSecrets.Generate"/>).
    /// </summary>
    public required string Secret { get; init; }

    /// <summary>
    /// After a rotation, the app password this one replaced, which works until its <see cref="AppPasswordInfo.ExpiresAt"/>;
    /// null when nothing replaced still works, and for a password that replaced none.
    /// </summary>
    public AppPasswordInfo? Replaced { get; init; }

    /// <summary>Prints the app password with the secret masked, so the secret cannot reach a log this way.</summary>
    public override string ToString() {
        return $"AppPasswordIssued {{ Password = {Password}, Secret = *** }}";
    }
}

/// <summary>
/// The outcome of a successful credential check: whose credential it is, what it may be used for, and its id. The
/// default check, <see cref="IAppPasswords"/>, returns it for Elarion's store; an application that checks credentials
/// of its own returns one for its credential.
/// </summary>
public sealed record AppPasswordMatch {
    /// <summary>The credential's id; the value of the <see cref="AppPasswordClaimTypes.Id"/> claim.</summary>
    public required string Id { get; init; }

    /// <summary>The id of the user or the service account the credential belongs to, as <c>ICurrentUser.UserId</c>.</summary>
    public required string UserId { get; init; }

    /// <summary>
    /// Whether the credential belongs to a person (the default) or a service account; the value of the
    /// <see cref="AppPasswordClaimTypes.PrincipalKind"/> claim.
    /// </summary>
    public AppPasswordPrincipalKind PrincipalKind { get; init; }

    /// <summary>
    /// The service account the credential belongs to, enabled, with the roles its principal gets; null for a person's.
    /// </summary>
    public ServiceAccount? ServiceAccount { get; init; }

    /// <summary>
    /// What uses the credential for its owner (ADR-0266), the values of the <see cref="AppPasswordClaimTypes.HolderKind"/>
    /// and <see cref="AppPasswordClaimTypes.HolderId"/> claims; null when nothing was named. It changes no permission.
    /// </summary>
    public AppPasswordHolder? Holder { get; init; }

    /// <summary>The credential's scope; the value of the <see cref="AppPasswordClaimTypes.Scope"/> claim.</summary>
    public required AppPasswordScope Scope { get; init; }

    /// <summary>When the credential stops working; null when it does not expire. An event can warn a client with it.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>
    /// When a rotation replaced the credential; null for a current one. An event can report who still uses the old secret.
    /// </summary>
    public DateTimeOffset? ReplacedAt { get; init; }

    /// <summary>
    /// Whether Elarion's store holds the credential: set by <see cref="IAppPasswords"/>, and kept when an application's check
    /// passes its match on. One of the application's own is not judged by that store.
    /// </summary>
    public bool IsStored { get; internal init; }
}

/// <summary>An app password as an <see cref="IAppPasswordStore"/> keeps it: its listing data and the hash of its secret.</summary>
public sealed record AppPasswordRecord {
    /// <summary>The app password's id (a version 7 GUID).</summary>
    public required Guid Id { get; init; }

    /// <summary>The id of the user or the service account it belongs to.</summary>
    public required string UserId { get; init; }

    /// <summary>Whether <see cref="UserId"/> is a person or a service account.</summary>
    public AppPasswordPrincipalKind PrincipalKind { get; init; }

    /// <summary>
    /// The service account it belongs to, which <see cref="IAppPasswordStore.FindByHashAsync"/> and
    /// <see cref="IAppPasswordStore.FindManyAsync"/> read with it; null for a person's, and where a store only lists. Without it a service account's app password never verifies.
    /// </summary>
    public ServiceAccount? ServiceAccount { get; init; }

    /// <summary>What uses it for its owner; null when the application named nothing.</summary>
    public AppPasswordHolder? Holder { get; init; }

    /// <summary>The name the user gave it.</summary>
    public required string Name { get; init; }

    /// <summary>What it may be used for.</summary>
    public required AppPasswordScope Scope { get; init; }

    /// <summary>The hash of the secret, as <see cref="AppPasswordSecrets.ComputeHash"/> computes it.</summary>
    public required string Hash { get; init; }

    /// <summary>When it was created.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>When it was last used; null when never.</summary>
    public DateTimeOffset? LastUsedAt { get; init; }

    /// <summary>When it stops working; null when it does not expire.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>When a rotation replaced it; null for a current one.</summary>
    public DateTimeOffset? ReplacedAt { get; init; }

    /// <summary>The current app password that stands in its place; null for a current one.</summary>
    public Guid? ReplacedById { get; init; }

    /// <summary>Its owner.</summary>
    /// <returns>The person or the service account.</returns>
    public AppPasswordOwner GetOwner() {
        return AppPasswordOwner.Of(PrincipalKind, UserId);
    }

    /// <summary>The record without its hash.</summary>
    public AppPasswordInfo ToInfo() {
        return new AppPasswordInfo {
            Id = Id, UserId = UserId, PrincipalKind = PrincipalKind, Holder = Holder, Name = Name, Scope = Scope,
            CreatedAt = CreatedAt, LastUsedAt = LastUsedAt, ExpiresAt = ExpiresAt, ReplacedAt = ReplacedAt, ReplacedById = ReplacedById,
        };
    }
}
