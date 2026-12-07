using Elarion.Sql;

namespace Elarion.Blobs.PostgreSql;

/// <summary>
/// The durable staging row of an in-progress resumable upload, persisted by <see cref="PostgreSqlStagedUploadStore"/>:
/// a row of <c>staged_uploads</c>, the table the package's <c>Elarion.Blobs.StagedUploads</c> migration stream creates
/// (ADR-0145).
/// </summary>
[SqlRecord("staged_uploads")]
internal sealed partial record StagedUploadRow {
    /// <summary>The opaque upload id.</summary>
    [SqlKey]
    public required string Id { get; init; }

    /// <summary>The blob container the completed upload is stored in.</summary>
    public required string Container { get; init; }

    /// <summary>The collision-safe storage name the completed upload is stored under.</summary>
    public required string Name { get; init; }

    /// <summary>The declared total size in bytes, or <see langword="null"/> while the length is deferred.</summary>
    public long? Length { get; init; }

    /// <summary>The number of bytes received so far.</summary>
    [SqlColumn("upload_offset")]
    public long Offset { get; init; }

    /// <summary>The content type the completed blob is stored with.</summary>
    public required string ContentType { get; init; }

    /// <summary>Opaque transport metadata carried with the session, or <see langword="null"/>.</summary>
    public string? Metadata { get; init; }

    /// <summary>The id of the user that created the upload, or <see langword="null"/>.</summary>
    public string? OwnerId { get; init; }

    /// <summary>
    /// When the session expires and may be reclaimed: the creation expiry while in progress, the completed-retention
    /// deadline once complete.
    /// </summary>
    public DateTimeOffset ExpiresAt { get; init; }

    /// <summary>When the session was created.</summary>
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>The id of the produced blob once complete, or <see langword="null"/> while in progress.</summary>
    public string? BlobId { get; init; }

    /// <summary>The staged bytes received so far; empty once the upload completes.</summary>
    public required byte[] Data { get; init; }
}

/// <summary>
/// The columns of a <c>staged_uploads</c> row without the staged bytes: everything a status probe or an append's
/// pre-check needs, so a HEAD or PATCH on a large upload does not transfer what was received so far.
/// </summary>
[SqlRecord("staged_uploads")]
internal sealed partial record StagedUploadHeader {
    /// <summary>The opaque upload id.</summary>
    public required string Id { get; init; }

    /// <summary>The declared total size in bytes, or <see langword="null"/> while the length is deferred.</summary>
    public long? Length { get; init; }

    /// <summary>The number of bytes received so far.</summary>
    [SqlColumn("upload_offset")]
    public long Offset { get; init; }

    /// <summary>The content type the completed blob is stored with.</summary>
    public required string ContentType { get; init; }

    /// <summary>Opaque transport metadata, or <see langword="null"/>.</summary>
    public string? Metadata { get; init; }

    /// <summary>The id of the user that created the upload, or <see langword="null"/>.</summary>
    public string? OwnerId { get; init; }

    /// <summary>When the session expires.</summary>
    public DateTimeOffset ExpiresAt { get; init; }

    /// <summary>The id of the produced blob once complete, or <see langword="null"/> while in progress.</summary>
    public string? BlobId { get; init; }
}
