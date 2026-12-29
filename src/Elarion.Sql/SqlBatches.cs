using System.Data;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace Elarion.Sql;

/// <summary>
/// The read of a query in batches (ADR-0251), behind
/// <see cref="SqlSessionExtensions.QueryBatchesAsync{T}(ISqlStatementSession, SqlStatement, int, CancellationToken)"/>.
/// </summary>
public static class SqlBatches {
    /// <summary>
    /// The rows of a batch when a call names no size: few enough that a batch at a few hundred bytes a row holds a few
    /// megabytes, and enough that the round trips do not decide how long the read takes.
    /// </summary>
    public const int DefaultSize = 10_000;

    // Two enumerations can be open on one connection, so a cursor's name is never used twice in the process.
    private static long _cursors;

    internal static async IAsyncEnumerable<IReadOnlyList<T>> ReadAsync<T>(
        ISqlStatementSession session, SqlStatement sql, int batchSize,
        [EnumeratorCancellation] CancellationToken cancellationToken)
        where T : ISqlRecord<T> {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(sql);
        sql.EnsureBuilt();
        ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);
        if (session.CurrentTransaction is null && System.Transactions.Transaction.Current is null)
            throw new InvalidOperationException(
                "A read in batches needs a transaction, which its cursor lives in: run QueryBatchesAsync in a unit of work " +
                "or a transaction. A read that writes nothing meanwhile is QueryUnbufferedAsync, which needs none.");

        var connection = await session.ConnectionToRunAsync(cancellationToken).ConfigureAwait(false);
        if (!SqlProviderDetection.IsNpgsql(connection))
            throw new NotSupportedException(
                (SqlProviderDetection.IsSqlite(connection) ? "SQLite" : $"'{connection.GetType().FullName}'") +
                " has no server-side cursor, so QueryBatchesAsync runs on PostgreSQL only. Stream the rows with " +
                "QueryUnbufferedAsync, or read keyset pages with QueryKeysetPageAsync.");

        var wasClosed = await SqlKeyStatements.OpenAsync(connection, cancellationToken).ConfigureAwait(false);
        try {
            var cursor = "elarion_batches_" + Interlocked.Increment(ref _cursors).ToString(CultureInfo.InvariantCulture);
            var declare = SqlStatement.Verbatim($"DECLARE {cursor} NO SCROLL CURSOR FOR\n") + sql;
            await session.ExecuteAsync(declare, cancellationToken).ConfigureAwait(false);
            try {
                var fetch = SqlStatement.Verbatim(
                    $"FETCH {batchSize.ToString(CultureInfo.InvariantCulture)} FROM {cursor}");
                // A batch that grows as it is read copies its array, onto the large object heap past 85 KB. The first one
                // is not sized by a larger batch size, which may be far above the rows there are; the next follow a full one.
                var capacity = Math.Min(batchSize, DefaultSize);
                while (true) {
                    var batch = await FetchAsync<T>(session, fetch, capacity, cancellationToken).ConfigureAwait(false);
                    capacity = batchSize;
                    var isLast = batch.Count < batchSize;
                    if (batch.Count > 0) yield return batch;

                    if (isLast) break;
                }
            }
            finally {
                await CloseAsync(session, cursor).ConfigureAwait(false);
            }
        }
        finally {
            if (wasClosed) await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    private static async Task<List<T>> FetchAsync<T>(
        ISqlStatementSession session, SqlStatement fetch, int capacity, CancellationToken cancellationToken)
        where T : ISqlRecord<T> {
        // From the session each time: the loop body may have run in another tenant, and the session then sets this one's
        // again before the fetch, which the row policy filters.
        var connection = await session.ConnectionToRunAsync(cancellationToken).ConfigureAwait(false);
        var command = fetch.CreateCommandToRun(connection);
        await using (command.ConfigureAwait(false)) {
            if (session.CurrentTransaction is { } transaction) command.Transaction = transaction;
            var reader = await command.RunReaderAsync(session, CommandBehavior.SingleResult, cancellationToken).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false)) {
                var rows = new List<T>(capacity);
                await foreach (var row in T.SqlMapper.ReadAllStreamAsync(reader, cancellationToken).ConfigureAwait(false))
                    rows.Add(row);

                return rows;
            }
        }
    }

    // The cursor ends with its transaction anyway, and what usually makes a close fail is a transaction the caller's own
    // exception, a failed fetch or a cancellation aborted: that exception is the one the caller must see. Not the caller's
    // token either, since a cancelled one would leave the cursor open.
    private static async ValueTask CloseAsync(ISqlStatementSession session, string cursor) {
        try {
            await session.ExecuteAsync(SqlStatement.Verbatim("CLOSE " + cursor), CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch {
            // The transaction's end closes it.
        }
    }
}
