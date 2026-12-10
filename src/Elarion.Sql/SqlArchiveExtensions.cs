namespace Elarion.Sql;

/// <summary>
/// The set-based moves of a record with <see cref="SqlArchiveAttribute">[SqlArchive]</see> (ADR-0155), for the child
/// rows a handler archives with their parent: <c>db.ArchiveWhereAsync&lt;OrderLine&gt;($"order_id = {id}", stamp)</c>.
/// The predicate is the caller's SQL, its values bound as parameters; the generator writes the column lists around it.
/// Nothing archives children by itself: the handler archives what belongs together, in the unit of work.
/// </summary>
/// <remarks>
/// A move runs on the session's connection and joins its transaction; on PostgreSQL it is one statement, elsewhere a
/// copy and a delete in the session's transaction or in one of their own. A predicate that renders to nothing is
/// refused before anything is sent, because it would move every row.
/// </remarks>
public static class SqlArchiveExtensions {
    /// <summary>
    /// Moves the live rows of <typeparamref name="T"/> that <paramref name="predicate"/> selects into the archive table,
    /// with <paramref name="stamp"/>; answers how many were moved.
    /// </summary>
    /// <exception cref="ArgumentException">The predicate is empty; before anything is sent.</exception>
    public static ValueTask<int> ArchiveWhereAsync<T>(
        this ISqlStatementSession session, SqlStatement predicate, SqlArchiveStamp stamp,
        CancellationToken cancellationToken = default)
        where T : ISqlArchivableRecord<T> {
        return SqlArchiveStatements.ArchiveWhereAsync<T>(session, predicate, stamp, cancellationToken);
    }

    /// <inheritdoc cref="ArchiveWhereAsync{T}(ISqlStatementSession, SqlStatement, SqlArchiveStamp, CancellationToken)"/>
    public static ValueTask<int> ArchiveWhereAsync<T>(
        this ISqlStatementSession session, SqlInterpolatedStringHandler predicate, SqlArchiveStamp stamp,
        CancellationToken cancellationToken = default)
        where T : ISqlArchivableRecord<T> {
        return SqlArchiveStatements.ArchiveWhereAsync<T>(session, new SqlStatement(predicate), stamp, cancellationToken);
    }

    /// <summary>
    /// Moves the archived rows of <typeparamref name="T"/> that <paramref name="predicate"/> selects back into the live
    /// table; answers how many were moved. The predicate is over the archive table, so it may name
    /// <c>archived_at</c> and <c>archived_by</c>. A row whose key a live row has again fails with the database's
    /// unique violation, and nothing is moved.
    /// </summary>
    /// <exception cref="ArgumentException">The predicate is empty; before anything is sent.</exception>
    public static ValueTask<int> RestoreWhereAsync<T>(
        this ISqlStatementSession session, SqlStatement predicate, CancellationToken cancellationToken = default)
        where T : ISqlArchivableRecord<T> {
        return SqlArchiveStatements.RestoreWhereAsync<T>(session, predicate, cancellationToken);
    }

    /// <inheritdoc cref="RestoreWhereAsync{T}(ISqlStatementSession, SqlStatement, CancellationToken)"/>
    public static ValueTask<int> RestoreWhereAsync<T>(
        this ISqlStatementSession session, SqlInterpolatedStringHandler predicate, CancellationToken cancellationToken = default)
        where T : ISqlArchivableRecord<T> {
        return SqlArchiveStatements.RestoreWhereAsync<T>(session, new SqlStatement(predicate), cancellationToken);
    }
}
