using System.ComponentModel;
using System.Data.Common;

namespace Elarion.Sql;

/// <summary>
/// The binary COPY writer of a record (ADR-0174), generated under
/// <c>[assembly: UseElarionSql(Provider = SqlProvider.Npgsql)]</c> and reached through
/// <see cref="ISqlRecord{TSelf}.CopyIn"/>. Call
/// <see cref="SqlSessionExtensions.CopyInAsync{T}(ISqlStatementSession, IEnumerable{T}, CancellationToken)"/> instead;
/// this type is the seam that keeps <c>Elarion.Sql</c> free of a provider reference.
/// </summary>
/// <typeparam name="T">The record the writer copies.</typeparam>
[EditorBrowsable(EditorBrowsableState.Never)]
public abstract class SqlCopyIn<T> {
    /// <summary>Whether the writer can copy on <paramref name="connection"/> (a PostgreSQL connection).</summary>
    public abstract bool CanCopy(DbConnection connection);

    /// <summary>
    /// The staged copy of the record's table: for a table whose row-level security applies to the login (PostgreSQL
    /// refuses <c>COPY … FROM</c> there), and for an upsert, whose conflict clause <c>COPY</c> cannot carry.
    /// </summary>
    public abstract SqlCopyStaging Staging { get; }

    /// <summary>
    /// Copies <paramref name="rows"/> on the open <paramref name="connection"/>, inside its current transaction, and
    /// answers the number of rows written. A row is read only when the one before it was written.
    /// </summary>
    /// <param name="connection">The open connection.</param>
    /// <param name="rows">The rows; the caller disposes them.</param>
    /// <param name="tenant">
    /// The tenant of a tenant-scoped record (ADR-0190), through which each row's tenant is written: stamped when unset,
    /// refused when another, so a refused row aborts the copy before it completes. <see langword="null"/> for a record
    /// that is not tenant-scoped.
    /// </param>
    /// <param name="staged">
    /// Whether the rows go into <see cref="SqlCopyStaging.Table"/>, which the open transaction holds, instead of the table.
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public abstract ValueTask<long> CopyAsync(DbConnection connection, SqlRowSource<T> rows, SqlTenantStamp? tenant,
        bool staged, CancellationToken cancellationToken);
}
