using System.ComponentModel;
using System.Data.Common;

namespace Elarion.Sql;

/// <summary>
/// The staged copy of a record's table (ADR-0174, amended 2026-12-21): PostgreSQL refuses <c>COPY … FROM</c> on a table
/// whose row-level security applies to the login (a forced tenant policy, ADR-0190, or the application's own), so the
/// rows are copied into a temporary table and moved with one <c>INSERT … SELECT</c>, which the policy checks row by row.
/// An upsert of many rows (ADR-0289) moves them with its conflict clause, which <c>COPY</c> cannot carry.
/// Generated with the record's COPY writer; call <see cref="SqlSessionExtensions.CopyInAsync{T}(ISqlStatementSession, IEnumerable{T}, CancellationToken)"/> instead.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class SqlCopyStaging {
    /// <summary>The temporary table a staged copy writes, dropped after the move and at the end of the transaction.</summary>
    public const string Table = "pg_temp.elarion_copy_in";

    private readonly string _rowSecurityActive;
    private readonly string _create;
    private readonly string _move;

    /// <summary>The staging of <paramref name="table"/>'s columns <paramref name="columns"/>, both as SQL.</summary>
    /// <param name="table">The record's table, quoted and qualified as its statements name it.</param>
    /// <param name="columns">The columns the copy writes, comma-separated, in the order it writes them.</param>
    public SqlCopyStaging(string table, string columns) {
        ArgumentException.ThrowIfNullOrEmpty(table);
        ArgumentException.ThrowIfNullOrEmpty(columns);
        // row_security_active(text) parses the name as a table reference does, quotes and search_path included.
        _rowSecurityActive = "SELECT row_security_active('" + table.Replace("'", "''", StringComparison.Ordinal) + "')";
        // Only the written columns, with their types and without the table's constraints: the move checks them, with
        // the defaults of the columns the copy leaves out. A staging table an earlier copy left in a transaction that
        // goes on (a cancellation between two of its statements) is dropped in the same round trip.
        _create = $"DROP TABLE IF EXISTS {Table}; "
                  + $"CREATE TEMPORARY TABLE elarion_copy_in ON COMMIT DROP AS SELECT {columns} FROM {table} WITH NO DATA";
        _move = $"INSERT INTO {table} ({columns}) SELECT {columns} FROM {Table}";
    }

    /// <summary>
    /// Copies the rows through the staging table when the table's row-level security applies to the
    /// connection's login, and answers the number of rows the move stored, which a <c>BEFORE INSERT</c> trigger that
    /// skips a row makes fewer than the rows copied, as a direct COPY answers; <see langword="null"/> when it does not,
    /// and the caller copies straight into the table.
    /// </summary>
    /// <param name="connection">The open connection.</param>
    /// <param name="copyStaged">Copies the rows into <see cref="Table"/>; called once the table exists.</param>
    /// <param name="transaction">The session's transaction, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the copy.</param>
    internal async ValueTask<long?> CopyIfRowSecurityAsync(DbConnection connection, Func<ValueTask<long>> copyStaged,
        DbTransaction? transaction, CancellationToken cancellationToken) {
        if (!await RowSecurityActiveAsync(connection, transaction, cancellationToken).ConfigureAwait(false)) return null;

        return (await CopyAndMoveAsync(connection, copyStaged, null, transaction, cancellationToken).ConfigureAwait(false))
            .Stored;
    }

    /// <summary>
    /// Copies the rows into the staging table and moves them into the record's table, with <paramref name="conflict"/>
    /// after the move's <c>SELECT</c> when there is one (ADR-0289). Answers the rows copied and the rows the move stored,
    /// which a trigger that skips a row, or a conflict clause that leaves one, makes fewer.
    /// </summary>
    /// <param name="connection">The open connection.</param>
    /// <param name="copyStaged">Copies the rows into <see cref="Table"/>; called once the table exists.</param>
    /// <param name="conflict">The move's text from <c>ORDER BY</c> or <c>ON CONFLICT</c> on, or <see langword="null"/>.</param>
    /// <param name="transaction">The session's transaction, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the copy.</param>
    internal async ValueTask<(long Copied, int Stored)> CopyAndMoveAsync(DbConnection connection,
        Func<ValueTask<long>> copyStaged, SqlStatement? conflict, DbTransaction? transaction,
        CancellationToken cancellationToken) {
        // The temporary table lives until the transaction ends: without the session's, the copy runs in one of its own.
        var own = transaction is null
            ? await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false)
            : null;
        try {
            await ExecuteAsync(connection, transaction ?? own, _create, cancellationToken).ConfigureAwait(false);
            var copied = await copyStaged().ConfigureAwait(false);
            var stored = conflict is null
                ? await ExecuteAsync(connection, transaction ?? own, _move, cancellationToken).ConfigureAwait(false)
                : await MoveAsync(connection, transaction ?? own, conflict, cancellationToken).ConfigureAwait(false);
            // Dropped now, not only at commit: a second copy in the same transaction creates it again.
            await ExecuteAsync(connection, transaction ?? own, "DROP TABLE " + Table, cancellationToken)
                .ConfigureAwait(false);
            if (own is not null) await own.CommitAsync(cancellationToken).ConfigureAwait(false);

            return (copied, stored);
        }
        catch {
            // Not the caller's token: a cancelled one would throw from the rollback and hide the failure.
            if (own is not null) await own.RollbackAsync(CancellationToken.None).ConfigureAwait(false);

            throw;
        }
        finally {
            if (own is not null) await own.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async ValueTask<bool> RowSecurityActiveAsync(DbConnection connection, DbTransaction? transaction,
        CancellationToken cancellationToken) {
        var command = connection.CreateCommand();
        await using (command.ConfigureAwait(false)) {
            command.Transaction = transaction;
            command.CommandText = _rowSecurityActive;
            return await command.RunScalarAsync(cancellationToken).ConfigureAwait(false) is true;
        }
    }

    private async ValueTask<int> MoveAsync(DbConnection connection, DbTransaction? transaction, SqlStatement conflict,
        CancellationToken cancellationToken) {
        var command = connection.CreateCommand();
        await using (command.ConfigureAwait(false)) {
            command.Transaction = transaction;
            (SqlStatement.Verbatim(_move + " ") + conflict).ApplyTo(command);
            SqlCommandListeners.Notify(command);
            return await command.RunNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static async ValueTask<int> ExecuteAsync(DbConnection connection, DbTransaction? transaction, string sql,
        CancellationToken cancellationToken) {
        var command = connection.CreateCommand();
        await using (command.ConfigureAwait(false)) {
            command.Transaction = transaction;
            command.CommandText = sql;
            return await command.RunNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
