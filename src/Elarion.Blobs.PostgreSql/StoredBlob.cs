using Elarion.Sql;

namespace Elarion.Blobs.PostgreSql;

/// <summary>
/// The metadata of a blob stored by <see cref="PostgreSqlBlobStore"/>: a row of <c>stored_blobs</c>, the table the
/// package's <c>Elarion.Blobs</c> migration stream creates (ADR-0145). The content is a row of its own in
/// <c>blob_contents</c> (<see cref="BlobContentRow"/>), deleted with this one by the foreign key's cascade.
/// </summary>
[SqlRecord("stored_blobs")]
internal sealed partial record StoredBlob {
    /// <summary>The unique blob identifier (a Guid v7, as text).</summary>
    [SqlKey]
    public required string Id { get; init; }

    /// <summary>The logical grouping that contains the blob.</summary>
    public required string Container { get; init; }

    /// <summary>The blob name within the container; unique per container.</summary>
    public required string Name { get; init; }

    /// <summary>The blob MIME type.</summary>
    public required string ContentType { get; init; }

    /// <summary>The content length in bytes.</summary>
    public long Size { get; init; }

    /// <summary>When the blob was stored.</summary>
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>The lifecycle state, stored as its integer value (<see cref="BlobLifecycleState.Pending"/> is 0).</summary>
    [SqlEnum(SqlEnumStorage.Number)]
    public BlobLifecycleState State { get; init; }

    /// <summary>When a pending blob may be garbage collected; <see langword="null"/> when it does not expire.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>The id of the principal that owns the blob, or <see langword="null"/>.</summary>
    public string? OwnerId { get; init; }

    /// <summary>
    /// The SHA-256 of the content, as 64 lower-case hex characters, computed while the content was written;
    /// <see langword="null"/> for a blob stored before the store recorded hashes.
    /// </summary>
    public string? ContentSha256 { get; init; }
}
