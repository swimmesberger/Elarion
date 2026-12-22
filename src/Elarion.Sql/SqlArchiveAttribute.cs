namespace Elarion.Sql;

/// <summary>
/// Gives a keyed <see cref="SqlRecordAttribute">[SqlRecord]</see> an archive table (ADR-0155): a row that is deleted
/// softly moves into it with the time and the caller of the archiving, and the live table holds live rows only, so
/// no query of it needs a "deleted" predicate. The generator emits <c>ArchiveAsync</c>, <c>RestoreAsync</c> and
/// <c>FindArchivedAsync</c> by key on <see cref="ISqlSession"/>, the record <c>{Type}Archived</c> that reads the
/// archive, and the record's part of <see cref="SqlArchiveExtensions.ArchiveWhereAsync{T}(ISqlStatementSession, SqlStatement, SqlArchiveStamp, CancellationToken)"/>
/// for its child rows. <c>DeleteAsync</c> stays a real delete.
/// </summary>
/// <remarks>
/// <para>
/// The archive table has every column of the live table, with the same types and nullability, plus
/// <c>archived_at</c> (the instant, not null) and <c>archived_by</c> (the caller, text), and no primary key, unique
/// key or foreign key, so that archiving can never fail on one. With a schema snapshot in the project the build
/// checks that (<c>ELSQL032</c>, <c>ELSQL033</c>), and that the record maps every column of the live table, because
/// archiving moves the columns the record maps (<c>ELSQL034</c>). The record needs a key (<c>ELSQL031</c>).
/// </para>
/// <para>
/// On PostgreSQL one archive table is <c>CREATE TABLE orders_archive (LIKE orders, archived_at timestamptz NOT NULL,
/// archived_by text NULL);</c>: <c>LIKE</c> without <c>INCLUDING</c> copies the columns, their types and their
/// <c>NOT NULL</c>, and no key, default, identity or index.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [SqlRecord("orders")]
/// [SqlArchive(RetentionDays = 365)]
/// public sealed partial record Order {
///     [SqlKey] public required Guid Id { get; init; }
///     public required string Customer { get; init; }
/// }
///
/// await db.ArchiveAsync(Order.ByKey(id), SqlArchiveStamp.Of(time, user), ct);
/// IReadOnlyList&lt;OrderArchived&gt; archived = await db.FindArchivedAsync(Order.ByKey(id), ct);
/// await db.RestoreAsync(Order.ByKey(id), ct);
/// </code>
/// </example>
/// <param name="archiveTable">The archive table; <see langword="null"/> is the record's table with <c>_archive</c>
/// appended (<c>orders_archive</c>).</param>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct)]
public sealed class SqlArchiveAttribute(string? archiveTable = null) : Attribute {
    /// <summary>The archive table; <see langword="null"/> derives <c>{table}_archive</c>.</summary>
    public string? ArchiveTable { get; } = archiveTable;

    /// <summary>
    /// How many days an archived row is kept, counted from <c>archived_at</c>; 0, the default, keeps it until a
    /// statement deletes it. With a period the generated <c>{Type}Archived</c> gets <c>Retention</c> and
    /// <c>PurgeExpiredAsync</c>, which a job of the application runs on a schedule.
    /// </summary>
    public int RetentionDays { get; init; }
}
