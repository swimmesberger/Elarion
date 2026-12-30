using System.ComponentModel;
using System.Data.Common;

namespace Elarion.Sql;

/// <summary>
/// The binary COPY writer of a record (ADR-0174), generated under
/// <c>[assembly: UseElarionSql(Provider = SqlProvider.Npgsql)]</c> and reached through
/// <see cref="ISqlRecord{TSelf}.CopyIn"/>. Call <see cref="SqlSessionExtensions.CopyInAsync{T}(ISqlStatementSession, IEnumerable{T}, CancellationToken)"/> instead; this type is
/// the seam that keeps <c>Elarion.Sql</c> free of a provider reference.
/// </summary>
/// <typeparam name="T">The record the writer copies.</typeparam>
[EditorBrowsable(EditorBrowsableState.Never)]
public abstract class SqlCopyIn<T> {
    /// <summary>Whether the writer can copy on <paramref name="connection"/> (a PostgreSQL connection).</summary>
    public abstract bool CanCopy(DbConnection connection);

    /// <summary>
    /// Copies <paramref name="rows"/> on the open <paramref name="connection"/>, inside its current transaction, and
    /// answers the number of rows written.
    /// </summary>
    public abstract ValueTask<long> CopyAsync(DbConnection connection, IEnumerable<T> rows,
        CancellationToken cancellationToken);

    /// <summary>
    /// The staged copy of the record's table, which <c>CopyInAsync</c> takes when the table's row-level security applies
    /// to the login (PostgreSQL refuses <c>COPY … FROM</c> there); <see langword="null"/> when the writer cannot stage.
    /// </summary>
    public virtual SqlCopyStaging? Staging => null;

    /// <summary>
    /// Copies <paramref name="rows"/> into <see cref="SqlCopyStaging.Table"/>, which the open transaction of
    /// <paramref name="connection"/> holds.
    /// </summary>
    public virtual ValueTask<long> CopyStagedAsync(DbConnection connection, IEnumerable<T> rows,
        CancellationToken cancellationToken) {
        throw new NotSupportedException($"The COPY writer of {typeof(T)} has no staged copy.");
    }

    /// <summary>
    /// Copies the rows of a stream (ADR-0250) as <see cref="CopyAsync"/>
    /// copies a sequence, or as <see cref="CopyStagedAsync"/> does when <paramref name="staged"/>. The next row is read
    /// only once the row before it is written, so nothing of the stream is held.
    /// </summary>
    /// <param name="connection">The open connection.</param>
    /// <param name="rows">The stream, standing on its first row; the caller disposes it.</param>
    /// <param name="staged">Whether to write the staging table instead of the record's.</param>
    /// <param name="cancellationToken">Cancels the copy.</param>
    public virtual ValueTask<long> CopyStreamAsync(DbConnection connection, IAsyncEnumerator<T> rows,
        bool staged, CancellationToken cancellationToken) {
        throw new NotSupportedException(
            $"The COPY writer of {typeof(T)} copies no stream: its generated code is older than this version of " +
            "Elarion.Sql; rebuild the project that declares it.");
    }
}
