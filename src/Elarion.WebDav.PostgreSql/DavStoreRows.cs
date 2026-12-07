using Elarion.Sql;

namespace Elarion.WebDav.PostgreSql;

/// <summary>
/// A published collection: a row of <c>elarion_dav_collections</c>, with its address, its change counter and its
/// journal's low-water mark. The package's migration stream creates the table (ADR-0145).
/// </summary>
[SqlRecord("elarion_dav_collections")]
internal sealed partial record DavCollectionRow {
    /// <summary>The longest source name, key, member name, kind or media type: 255 characters.</summary>
    public const int MaxNameLength = 255;

    /// <summary>The longest object identifier: 1,024 characters.</summary>
    public const int MaxUidLength = 1024;

    /// <summary>The collection's id, <see cref="DavCollectionAddress.Id"/>.</summary>
    [SqlKey]
    public required Guid Id { get; init; }

    /// <summary>The collection kind, such as <c>calendar</c>.</summary>
    public required string Kind { get; init; }

    /// <summary>The source name.</summary>
    public required string Source { get; init; }

    /// <summary>The key within the source.</summary>
    public required string Key { get; init; }

    /// <summary>The change counter: the sync token's number.</summary>
    public required long SyncSeq { get; init; }

    /// <summary>The highest counter whose journal row was pruned; a token below it is invalid.</summary>
    public required long LowWater { get; init; }
}

/// <summary>A published object: a row of <c>elarion_dav_objects</c>, with its bytes, entity tag and the time span it covers.</summary>
[SqlRecord("elarion_dav_objects")]
internal sealed partial record DavObjectRow {
    /// <summary>The collection's id.</summary>
    [SqlKey]
    public required Guid CollectionId { get; init; }

    /// <summary>The member name, unique in the collection.</summary>
    [SqlKey]
    public required string Name { get; init; }

    /// <summary>The object's identifier (the iCalendar <c>UID</c>), unique in the collection.</summary>
    public required string Uid { get; init; }

    /// <summary>The strong entity tag, quoted.</summary>
    [SqlColumn("etag")]
    public required string ETag { get; init; }

    /// <summary>The stored bytes.</summary>
    public required byte[] Content { get; init; }

    /// <summary>The media type.</summary>
    public required string ContentType { get; init; }

    /// <summary>The first instant covered, or <see langword="null"/> for an object without a time.</summary>
    public DateTimeOffset? RangeStart { get; init; }

    /// <summary>The last instant covered, or <see langword="null"/> when unbounded.</summary>
    public DateTimeOffset? RangeEnd { get; init; }

    /// <summary>The length of <see cref="Content"/>.</summary>
    public required long Size { get; init; }
}

/// <summary>A row of a collection's change journal, <c>elarion_dav_changes</c>.</summary>
[SqlRecord("elarion_dav_changes")]
internal sealed partial record DavChangeRow {
    /// <summary>The collection's id.</summary>
    [SqlKey]
    public required Guid CollectionId { get; init; }

    /// <summary>The counter the change was given.</summary>
    [SqlKey]
    public required long Seq { get; init; }

    /// <summary>The member name.</summary>
    public required string Name { get; init; }

    /// <summary>What changed: 1 added, 2 changed, 3 removed (<see cref="DavChangeKind"/>).</summary>
    public required short Op { get; init; }

    /// <summary>When the change was recorded, for the journal's retention.</summary>
    public required DateTimeOffset ChangedAt { get; init; }
}

/// <summary>A member without its bytes: what a listing and a content-free lookup read.</summary>
[SqlRecord]
internal sealed partial record DavMemberRow {
    public required string Name { get; init; }

    [SqlColumn("etag")]
    public required string ETag { get; init; }

    public required string ContentType { get; init; }

    public required long Size { get; init; }

    public required string Uid { get; init; }
}

/// <summary>
/// One row of the change query: the collection's counter and low-water mark, and a journal row after the client's
/// token, or none (the columns of the outer join are <see langword="null"/>).
/// </summary>
[SqlRecord]
internal sealed partial record DavChangeFeedRow {
    public required long SyncSeq { get; init; }

    public required long LowWater { get; init; }

    public long? Seq { get; init; }

    public string? Name { get; init; }

    public short? Op { get; init; }
}
