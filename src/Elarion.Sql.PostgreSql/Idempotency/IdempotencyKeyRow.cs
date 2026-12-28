using Elarion.Sql;

namespace Elarion.Idempotency.PostgreSql;

/// <summary>
/// The persisted idempotency record: a row of <c>elarion_idempotency_keys</c>, the table the package's migration stream
/// creates (ADR-0145). The composite key <c>(Operation, Scope, Owner, Key)</c> is the unique constraint that serializes
/// concurrent duplicates (including across nodes, since every node contends on the same row). <see cref="Operation"/>
/// discriminates the record by handler so two different <c>[Idempotent]</c> handlers sharing a client-supplied key
/// never collide on one row. A non-user scope stores an empty <see cref="Owner"/> because a primary key column cannot
/// be nullable.
/// </summary>
[SqlRecord("elarion_idempotency_keys")]
internal sealed partial record IdempotencyKeyRow {
    /// <summary>The operation identity (the handler's request type name) that discriminates the record by handler.</summary>
    [SqlKey]
    public required string Operation { get; init; }

    /// <summary>The scope discriminator (<c>"user"</c>, <c>"global"</c>, or <c>"consumer"</c> for inbox rows).</summary>
    [SqlKey]
    public required string Scope { get; init; }

    /// <summary>
    /// The scope owner: a hashed user id for the user scope, the consuming handler's identity for an inbox row
    /// (<c>"consumer"</c> scope), or the empty string for a global key.
    /// </summary>
    [SqlKey]
    public required string Owner { get; init; }

    /// <summary>The client-supplied idempotency key value (for an inbox row: the delivered message id).</summary>
    [SqlKey]
    public required string Key { get; init; }

    /// <summary>A hash of the request body, used to reject reuse of the key with a different request.</summary>
    public string Fingerprint { get; init; } = string.Empty;

    /// <summary>Whether the record has been finalized with a stored outcome (a pending claim is not committed in the single-transaction model).</summary>
    public bool Completed { get; init; }

    /// <summary>Whether the stored <see cref="Payload"/> is a definitive-failure outcome rather than a success.</summary>
    public bool IsFailure { get; init; }

    /// <summary>The serialized outcome to replay, set on completion.</summary>
    public string? Payload { get; init; }

    /// <summary>When the record was first claimed.</summary>
    public DateTimeOffset CreatedOnUtc { get; init; }

    /// <summary>When the record was finalized.</summary>
    public DateTimeOffset? CompletedOnUtc { get; init; }

    /// <summary>When the record stops being replayable and becomes eligible for purge; <see langword="null"/> for a permanent key.</summary>
    public DateTimeOffset? ExpiresOnUtc { get; init; }

    /// <summary>How often the row was written: 1 by the claim, 2 once completed.</summary>
    public int Version { get; init; }
}
