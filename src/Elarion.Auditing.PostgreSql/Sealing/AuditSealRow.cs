using Elarion.Sql;

namespace Elarion.Auditing.PostgreSql;

/// <summary>
/// One entry of the chain that seals the audit trail (ADR-0229): a row of <c>elarion_audit_seals</c>. A <c>seal</c>
/// covers the records that carry its number; a <c>purge</c> says that the records of every seal up to
/// <see cref="PurgedThrough"/> were removed by retention. Each entry carries the signature of the one before it, so
/// the entries form one chain, and is signed with a key that is not in the database.
/// </summary>
/// <remarks>The framework inserts entries and never changes or removes one.</remarks>
[SqlRecord("elarion_audit_seals")]
internal sealed partial record AuditSealRow {
    public const string SealKind = "seal";

    public const string PurgeKind = "purge";

    /// <summary>The entry's number: 1 for the first, one more for each next.</summary>
    [SqlKey]
    public required long SealNo { get; init; }

    /// <summary><see cref="SealKind"/> or <see cref="PurgeKind"/>.</summary>
    public required string Kind { get; init; }

    /// <summary>When the entry was made.</summary>
    public required DateTimeOffset SealedAtUtc { get; init; }

    /// <summary>The records a seal covers, or the records a purge removed.</summary>
    public required long RecordCount { get; init; }

    /// <summary>The newest record a seal covers, which retention compares with its window.</summary>
    public DateTimeOffset? LastOccurredAtUtc { get; init; }

    /// <summary>SHA-256 over the canonical bytes of a seal's records, in the order of their ids.</summary>
    public byte[]? RecordsDigest { get; init; }

    /// <summary>For a purge: the number up to which the seals have no records any more.</summary>
    public long? PurgedThrough { get; init; }

    /// <summary>The id of the key the entry was signed with.</summary>
    public required string KeyId { get; init; }

    /// <summary>The signature of the entry before this one; <see langword="null"/> for the first.</summary>
    public byte[]? PreviousSignature { get; init; }

    /// <summary>The signature over every other column.</summary>
    public required byte[] Signature { get; init; }
}
