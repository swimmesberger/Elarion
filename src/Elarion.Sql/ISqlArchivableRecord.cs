namespace Elarion.Sql;

/// <summary>
/// The contract a keyed <see cref="SqlRecordAttribute">[SqlRecord]</see> with <see cref="SqlArchiveAttribute">[SqlArchive]</see>
/// implements (ADR-0155): the texts of the statements that move its rows between the live table and the archive
/// table. The generator implements it explicitly on the record's generated partial. Application code never reads it:
/// it calls the generated <c>ArchiveAsync</c>, <c>RestoreAsync</c> and <c>FindArchivedAsync</c>, or
/// <see cref="SqlArchiveExtensions"/>.
/// </summary>
/// <typeparam name="TSelf">The record.</typeparam>
public interface ISqlArchivableRecord<TSelf> : ISqlRecord<TSelf>
    where TSelf : ISqlArchivableRecord<TSelf> {
    /// <summary>The statement texts of the record's archive.</summary>
    static abstract SqlArchiveTexts ArchiveTexts { get; }
}
