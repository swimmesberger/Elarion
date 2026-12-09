using System.ComponentModel;

namespace Elarion.Sql;

/// <summary>
/// The statement texts of a record's archive table (ADR-0155), composed once from the pieces the generator knows: the
/// two tables, the column lists and the key predicate. Every move has two forms. On PostgreSQL it is one statement, a
/// <c>DELETE … RETURNING</c> feeding an <c>INSERT</c>, so the row that is inserted is exactly the row that was deleted.
/// On other databases it is a copy and a delete in one transaction; SQLite holds its one write lock from the copy to
/// the delete, so no other writer comes between them.
/// </summary>
/// <remarks>
/// The only predicates written here are the record's key with its version, and the archive's own time for the purge.
/// A predicate of a set-based move is the caller's, spliced between a prefix and a suffix.
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class SqlArchiveTexts {
    /// <summary>The column of the archive table that holds the instant of the archiving.</summary>
    public const string ArchivedAtColumn = "archived_at";

    /// <summary>The column of the archive table that holds the caller of the archiving.</summary>
    public const string ArchivedByColumn = "archived_by";

    /// <summary>The parameter of the purge: rows archived before it are deleted.</summary>
    public const string ArchivedBeforeParameter = "archived_before";

    /// <summary>Composes the texts.</summary>
    /// <param name="table">The live table.</param>
    /// <param name="archiveTable">The archive table.</param>
    /// <param name="selectedColumns">Every column the record reads, comma-separated: what a read of the archive selects.</param>
    /// <param name="movedColumns">The columns a move copies: the record's columns but PostgreSQL's system columns.</param>
    /// <param name="restoredColumns">The columns a restore writes back: the moved ones but those the database assigns
    /// and that are not part of the key.</param>
    /// <param name="overridesSystemValue">Whether a restore on PostgreSQL writes a key the database assigns
    /// (<c>OVERRIDING SYSTEM VALUE</c>).</param>
    /// <param name="keyPredicate">The key predicate (<c>id = @id</c>).</param>
    /// <param name="versionPredicate">The version predicate (<c>version = @version</c>), or <see langword="null"/>.</param>
    /// <param name="retention">How long an archived row is kept, or <see langword="null"/>.</param>
    public SqlArchiveTexts(
        string table, string archiveTable, string selectedColumns, string movedColumns, string restoredColumns,
        bool overridesSystemValue, string keyPredicate, string? versionPredicate, TimeSpan? retention = null) {
        ArgumentException.ThrowIfNullOrEmpty(table);
        ArgumentException.ThrowIfNullOrEmpty(archiveTable);
        ArgumentException.ThrowIfNullOrEmpty(movedColumns);
        ArgumentException.ThrowIfNullOrEmpty(restoredColumns);
        ArgumentException.ThrowIfNullOrEmpty(keyPredicate);

        Table = table;
        ArchiveTable = archiveTable;
        Retention = retention;
        var stamped = $"{movedColumns}, {ArchivedAtColumn}, {ArchivedByColumn}";
        var stamp = $"{movedColumns}, @{ArchivedAtColumn}, @{ArchivedByColumn}";
        var overriding = overridesSystemValue ? " OVERRIDING SYSTEM VALUE" : "";

        ArchiveWherePrefix = $"WITH moved AS (DELETE FROM {table} WHERE ";
        ArchiveWhereSuffix = $" RETURNING {movedColumns}) INSERT INTO {archiveTable} ({stamped}) SELECT {stamp} FROM moved";
        CopyToArchiveWherePrefix = $"INSERT INTO {archiveTable} ({stamped}) SELECT {stamp} FROM {table} WHERE ";
        DeleteWherePrefix = $"DELETE FROM {table} WHERE ";
        RestoreWherePrefix = $"WITH moved AS (DELETE FROM {archiveTable} WHERE ";
        RestoreWhereSuffix =
            $" RETURNING {restoredColumns}) INSERT INTO {table} ({restoredColumns}){overriding} SELECT {restoredColumns} FROM moved";
        CopyFromArchiveWherePrefix =
            $"INSERT INTO {table} ({restoredColumns}) SELECT {restoredColumns} FROM {archiveTable} WHERE ";
        DeleteArchivedWherePrefix = $"DELETE FROM {archiveTable} WHERE ";

        ArchiveByKey = ArchiveWherePrefix + keyPredicate + ArchiveWhereSuffix;
        CopyToArchiveByKey = CopyToArchiveWherePrefix + keyPredicate;
        DeleteByKey = DeleteWherePrefix + keyPredicate;
        if (versionPredicate is not null) {
            var both = keyPredicate + " AND " + versionPredicate;
            ArchiveByKeyAndVersion = ArchiveWherePrefix + both + ArchiveWhereSuffix;
            CopyToArchiveByKeyAndVersion = CopyToArchiveWherePrefix + both;
            DeleteByKeyAndVersion = DeleteWherePrefix + both;
        }

        ExistsByKey = $"SELECT 1 FROM {table} WHERE {keyPredicate}";
        RestoreByKey = RestoreWherePrefix + keyPredicate + RestoreWhereSuffix;
        CopyFromArchiveByKey = CopyFromArchiveWherePrefix + keyPredicate;
        DeleteArchivedByKey = DeleteArchivedWherePrefix + keyPredicate;
        SelectArchived = $"SELECT {selectedColumns}, {ArchivedAtColumn}, {ArchivedByColumn} FROM {archiveTable}";
        FindArchivedByKey = $"{SelectArchived} WHERE {keyPredicate} ORDER BY {ArchivedAtColumn} DESC";
        InsertArchived =
            $"INSERT INTO {archiveTable} ({stamped}) VALUES ({string.Join(", ", movedColumns.Split(", ").Select(static column => "@" + SqlParameterNames.Of(column)))}, @{ArchivedAtColumn}, @{ArchivedByColumn})";
        Purge = $"DELETE FROM {archiveTable} WHERE {ArchivedAtColumn} < @{ArchivedBeforeParameter}";
    }

    /// <summary>The live table.</summary>
    public string Table { get; }

    /// <summary>The archive table.</summary>
    public string ArchiveTable { get; }

    /// <summary>How long an archived row is kept, or <see langword="null"/> for as long as no statement deletes it.</summary>
    public TimeSpan? Retention { get; }

    /// <summary>PostgreSQL: the move of the rows a predicate selects, up to the predicate.</summary>
    public string ArchiveWherePrefix { get; }

    /// <summary>PostgreSQL: the move of the rows a predicate selects, after the predicate.</summary>
    public string ArchiveWhereSuffix { get; }

    /// <summary>Other databases: the copy of the rows a predicate selects into the archive, up to the predicate.</summary>
    public string CopyToArchiveWherePrefix { get; }

    /// <summary>The delete of the live rows a predicate selects, up to the predicate.</summary>
    public string DeleteWherePrefix { get; }

    /// <summary>PostgreSQL: the move back of the archived rows a predicate selects, up to the predicate.</summary>
    public string RestoreWherePrefix { get; }

    /// <summary>PostgreSQL: the move back of the archived rows a predicate selects, after the predicate.</summary>
    public string RestoreWhereSuffix { get; }

    /// <summary>Other databases: the copy of the archived rows a predicate selects into the live table, up to the predicate.</summary>
    public string CopyFromArchiveWherePrefix { get; }

    /// <summary>The delete of the archived rows a predicate selects, up to the predicate.</summary>
    public string DeleteArchivedWherePrefix { get; }

    /// <summary>PostgreSQL: the move of the row with the key.</summary>
    public string ArchiveByKey { get; }

    /// <summary>Other databases: the copy of the row with the key.</summary>
    public string CopyToArchiveByKey { get; }

    /// <summary>The delete of the live row with the key.</summary>
    public string DeleteByKey { get; }

    /// <summary>PostgreSQL: the move of the row with the key at a version; <see langword="null"/> without a version.</summary>
    public string? ArchiveByKeyAndVersion { get; }

    /// <summary>Other databases: the copy of the row with the key at a version.</summary>
    public string? CopyToArchiveByKeyAndVersion { get; }

    /// <summary>The delete of the live row with the key at a version.</summary>
    public string? DeleteByKeyAndVersion { get; }

    /// <summary>Whether a live row has the key: tells a changed row from a missing one.</summary>
    public string ExistsByKey { get; }

    /// <summary>PostgreSQL: the move back of the archived rows with the key.</summary>
    public string RestoreByKey { get; }

    /// <summary>Other databases: the copy of the archived rows with the key into the live table.</summary>
    public string CopyFromArchiveByKey { get; }

    /// <summary>The delete of the archived rows with the key.</summary>
    public string DeleteArchivedByKey { get; }

    /// <summary>The <c>SELECT</c> of every archived column, the record's and the stamp's.</summary>
    public string SelectArchived { get; }

    /// <summary>The archived rows with the key, the newest first.</summary>
    public string FindArchivedByKey { get; }

    /// <summary>The insert of one archived row, its moved columns and its stamp.</summary>
    public string InsertArchived { get; }

    /// <summary>The delete of the rows archived before <c>@archived_before</c>.</summary>
    public string Purge { get; }
}
