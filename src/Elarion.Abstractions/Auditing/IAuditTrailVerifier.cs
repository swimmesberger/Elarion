namespace Elarion.Abstractions.Auditing;

/// <summary>
/// Verifies a sealed audit trail (ADR-0229): that no sealed record was changed, removed or added, and that no seal
/// was changed, removed or forged. Registered by the sealing of the durable trail
/// (<c>AddElarionAuditSealing</c> in <c>Elarion.Auditing.PostgreSql</c>); scoped, so under a store per tenant it
/// verifies the trail of the tenant in scope.
/// </summary>
/// <example>
/// <code>
/// var verification = await verifier.VerifyAsync(ct);
/// if (!verification.Intact)
///     logger.LogCritical("The audit trail was tampered with: {Finding}", verification.Finding);
/// </code>
/// </example>
public interface IAuditTrailVerifier {
    /// <summary>
    /// Reads every seal and every record that was not purged, and answers what it found. It stops at the first
    /// seal that does not hold. It reads the whole trail: run it from a maintenance operation or a job on a schedule,
    /// not on a request a user waits for.
    /// </summary>
    ValueTask<AuditTrailVerification> VerifyAsync(CancellationToken cancellationToken = default);
}

/// <summary>What <see cref="IAuditTrailVerifier.VerifyAsync"/> found.</summary>
public sealed record AuditTrailVerification {
    /// <summary>Whether every seal and every sealed record holds.</summary>
    public required bool Intact { get; init; }

    /// <summary>What does not hold, in one sentence; <see langword="null"/> when <see cref="Intact"/>.</summary>
    public string? Finding { get; init; }

    /// <summary>The number of the first seal that does not hold; <see langword="null"/> when the finding names none.</summary>
    public long? BrokenSeal { get; init; }

    /// <summary>The seals that were verified, the records of purges among them.</summary>
    public required long Seals { get; init; }

    /// <summary>The records the verified seals cover and that are still in the trail.</summary>
    public required long SealedRecords { get; init; }

    /// <summary>
    /// The records no seal covers yet: written since the last seal. Nothing shows when one of them is changed or
    /// removed, so a number that keeps growing means that sealing does not run.
    /// </summary>
    public required long UnsealedRecords { get; init; }

    /// <summary>
    /// The sealed records with a tenant whose seal does not cover the tenant (ADR-0318): a change of their tenant alone would
    /// not show. A node of a build from before tenants were kept leaves them when it seals while a deployment runs; every
    /// other column of them is covered. A number that keeps growing means that such a node still runs.
    /// </summary>
    public long TenantNotCovered { get; init; }

    /// <summary>The newest seal; <see langword="null"/> when the trail has none.</summary>
    public AuditSealHead? Head { get; init; }
}

/// <summary>
/// The newest seal of an audit trail. Kept somewhere outside the database (the sealing logs it), it shows when the
/// end of the trail was cut off: a trail whose newest seal is older than a head once seen has lost seals.
/// </summary>
public sealed record AuditSealHead {
    /// <summary>The seal's number; seals are numbered from 1 without gaps.</summary>
    public required long Number { get; init; }

    /// <summary>When the seal was made.</summary>
    public required DateTimeOffset SealedAt { get; init; }

    /// <summary>The seal's signature, in hexadecimal.</summary>
    public required string Signature { get; init; }
}
