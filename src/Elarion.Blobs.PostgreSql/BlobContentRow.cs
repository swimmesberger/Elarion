using Elarion.Sql;

namespace Elarion.Blobs.PostgreSql;

/// <summary>
/// The content of a blob: a row of <c>blob_contents</c>, keyed by its <see cref="StoredBlob"/>'s id. The store never
/// materializes it through the mapper, since content streams through Npgsql in both directions; the record names the
/// table and its columns.
/// </summary>
[SqlRecord("blob_contents")]
internal sealed partial record BlobContentRow {
    /// <summary>The id of the blob the content belongs to.</summary>
    [SqlKey]
    public required string BlobId { get; init; }

    /// <summary>The content bytes.</summary>
    public required byte[] Data { get; init; }
}

/// <summary>
/// One entry of a listing page: a blob name, or under a delimiter a virtual-directory prefix. A result shape of the
/// listing query, not a table.
/// </summary>
[SqlRecord("blob_list_entries")]
internal sealed partial record BlobListEntryRow {
    /// <summary>The blob name or the prefix, delimiter included.</summary>
    public required string Entry { get; init; }

    /// <summary>Whether <see cref="Entry"/> is a virtual-directory prefix.</summary>
    public bool IsPrefix { get; init; }
}
