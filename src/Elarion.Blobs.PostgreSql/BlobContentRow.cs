using Elarion.Sql;

namespace Elarion.Blobs.PostgreSql;

/// <summary>
/// One content row (ADR-0254): a row of <c>blob_contents</c> holding the bytes of a blob, or of a staged upload while it
/// is in progress, from <see cref="ByteOffset"/> on. A blob's content is its rows in offset order; a row holds at most
/// <see cref="PostgreSqlBlobStoreOptions.ContentRowSize"/> bytes, except a blob stored before version 2 of the stream,
/// which kept its whole content in one row at offset 0. The store never materializes it through the mapper, since
/// content streams through Npgsql in both directions; the record names the table and its columns.
/// </summary>
[SqlRecord("blob_contents")]
internal sealed partial record BlobContentRow {
    /// <summary>The row's own key, a number the database assigns.</summary>
    [SqlKey]
    public long Id { get; init; }

    /// <summary>The id of the blob the row belongs to, or <see langword="null"/> while a staged upload holds it.</summary>
    public string? BlobId { get; init; }

    /// <summary>The id of the staged upload that holds the row while it is in progress, or <see langword="null"/>.</summary>
    public string? UploadId { get; init; }

    /// <summary>The position of the row's first byte in the content.</summary>
    public long ByteOffset { get; init; }

    /// <summary>The content bytes of the row.</summary>
    public required byte[] Content { get; init; }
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
