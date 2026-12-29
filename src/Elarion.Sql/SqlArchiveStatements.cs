using System.ComponentModel;
using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;
using Elarion.Abstractions;

namespace Elarion.Sql;

/// <summary>
/// The shared implementation of the archive statements (ADR-0155). The generator emits, per record with
/// <see cref="SqlArchiveAttribute">[SqlArchive]</see>, typed extension methods on <see cref="ISqlSession"/>
/// (<c>ArchiveAsync(Order.ByKey(id), stamp)</c>, <c>RestoreAsync</c>, <c>FindArchivedAsync</c>) that call these;
/// application code calls those, or <see cref="SqlArchiveExtensions"/> for a set of rows.
/// </summary>
/// <remarks>
/// <para>
/// A move runs on the session's connection and joins its transaction. On PostgreSQL it is one statement, which is
/// atomic by itself. On other databases it is a copy and a delete; without a transaction on the session they run in
/// one of their own, so a move is never half done.
/// </para>
/// <para>
/// Generic over the record and its key, resolved through static abstract members: no reflection, no boxing of the key.
/// </para>
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class SqlArchiveStatements {
    private enum Step {
        // PostgreSQL: the whole move in one statement.
        Move,
        // Other databases: the copy into the target table, then the delete from the source table.
        Copy,
        Delete
    }

    /// <summary>
    /// Moves the row with <paramref name="key"/> into the archive table, whatever its version, and answers whether a
    /// row was moved. A missing row is not an error.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public static async ValueTask<bool> ArchiveAsync<T, TKey>(
        ISqlStatementSession session, TKey key, SqlArchiveStamp stamp, CancellationToken cancellationToken)
        where T : ISqlKeyedRecord<T, TKey>, ISqlArchivableRecord<T>
        where TKey : struct {
        ArgumentNullException.ThrowIfNull(session);
        var connection = await session.ConnectionToRunAsync(cancellationToken).ConfigureAwait(false);
        var wasClosed = await SqlKeyStatements.OpenAsync(connection, cancellationToken).ConfigureAwait(false);
        try {
            return await MoveAsync(connection, session, (Key: key, Stamp: stamp), static (command, state, step) => {
                var texts = T.ArchiveTexts;
                command.CommandText = step switch {
                    Step.Move => texts.ArchiveByKey,
                    Step.Copy => texts.CopyToArchiveByKey,
                    _ => texts.DeleteByKey
                };
                T.BindKey(command, in state.Key);
                if (step != Step.Delete) BindStamp(command, state.Stamp);
            }, cancellationToken, SqlTenantRows.For<T>(session)).ConfigureAwait(false) > 0;
        }
        finally {
            if (wasClosed) await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Moves the stored row into the archive table when it is at the version of <paramref name="row"/>: success, a
    /// conflict error when the stored row has another version, a not-found error when no row has the key.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public static async ValueTask<Result> ArchiveAsync<T, TKey, TVersion>(
        ISqlStatementSession session, T row, SqlArchiveStamp stamp, CancellationToken cancellationToken)
        where T : ISqlVersionedRecord<T, TKey, TVersion>, ISqlArchivableRecord<T>
        where TKey : struct {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(row);
        var connection = await session.ConnectionToRunAsync(cancellationToken).ConfigureAwait(false);
        var wasClosed = await SqlKeyStatements.OpenAsync(connection, cancellationToken).ConfigureAwait(false);
        try {
            var moved = await MoveAsync(connection, session, (Row: row, Stamp: stamp), static (command, state, step) => {
                var texts = T.ArchiveTexts;
                command.CommandText = step switch {
                    Step.Move => texts.ArchiveByKeyAndVersion!,
                    Step.Copy => texts.CopyToArchiveByKeyAndVersion!,
                    _ => texts.DeleteByKeyAndVersion!
                };
                T.BindKeyAndVersion(command, state.Row);
                if (step != Step.Delete) BindStamp(command, state.Stamp);
            }, cancellationToken, SqlTenantRows.For<T>(session)).ConfigureAwait(false);
            if (moved > 0) return Result.Success();

            return await SqlKeyStatements.ExistsAsync<T, TKey>(
                    connection, session, T.KeyOf(row), T.ArchiveTexts.ExistsByKey, cancellationToken)
                .ConfigureAwait(false)
                ? SqlKeyStatements.Conflict()
                : SqlKeyStatements.NotFound();
        }
        finally {
            if (wasClosed) await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Moves the archived rows with <paramref name="key"/> back into the live table and answers whether one was moved.
    /// A key with several archived rows, or one that a live row has again, fails with the database's unique violation,
    /// and nothing is moved.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public static async ValueTask<bool> RestoreAsync<T, TKey>(
        ISqlStatementSession session, TKey key, CancellationToken cancellationToken)
        where T : ISqlKeyedRecord<T, TKey>, ISqlArchivableRecord<T>
        where TKey : struct {
        ArgumentNullException.ThrowIfNull(session);
        var connection = await session.ConnectionToRunAsync(cancellationToken).ConfigureAwait(false);
        var wasClosed = await SqlKeyStatements.OpenAsync(connection, cancellationToken).ConfigureAwait(false);
        try {
            return await MoveAsync(connection, session, key, static (command, state, step) => {
                var texts = T.ArchiveTexts;
                command.CommandText = step switch {
                    Step.Move => texts.RestoreByKey,
                    Step.Copy => texts.CopyFromArchiveByKey,
                    _ => texts.DeleteArchivedByKey
                };
                T.BindKey(command, in state);
            }, cancellationToken, SqlTenantRows.For<T>(session)).ConfigureAwait(false) > 0;
        }
        finally {
            if (wasClosed) await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>The archived rows with <paramref name="key"/>, the newest first; empty when none has it.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public static async ValueTask<IReadOnlyList<TArchived>> FindArchivedAsync<T, TKey, TArchived>(
        ISqlStatementSession session, TKey key, CancellationToken cancellationToken)
        where T : ISqlKeyedRecord<T, TKey>, ISqlArchivableRecord<T>
        where TKey : struct
        where TArchived : ISqlRecord<TArchived> {
        ArgumentNullException.ThrowIfNull(session);
        var connection = await session.ConnectionToRunAsync(cancellationToken).ConfigureAwait(false);
        var wasClosed = await SqlKeyStatements.OpenAsync(connection, cancellationToken).ConfigureAwait(false);
        try {
            var command = SqlKeyStatements.CreateCommand(connection, session, T.ArchiveTexts.FindArchivedByKey);
            await using (command.ConfigureAwait(false)) {
                T.BindKey(command, in key);
                SqlTenantRows.For<T>(session)?.Apply(command);
                var reader = await command.RunReaderAsync(session, CommandBehavior.SingleResult, cancellationToken)
                    .ConfigureAwait(false);
                await using (reader.ConfigureAwait(false)) {
                    return await TArchived.SqlMapper.ReadAllAsync(reader, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally {
            if (wasClosed) await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Deletes the rows of the archive table archived before <paramref name="archivedBefore"/>; answers how many.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public static async ValueTask<int> PurgeAsync<T>(
        ISqlStatementSession session, DateTimeOffset archivedBefore, CancellationToken cancellationToken)
        where T : ISqlArchivableRecord<T> {
        ArgumentNullException.ThrowIfNull(session);
        // A tenant-scoped record purges the tenant's archived rows; the system scope purges every tenant's (ADR-0190).
        var tenant = SqlTenantRows.For<T>(session);
        var connection = await session.ConnectionToRunAsync(cancellationToken).ConfigureAwait(false);
        var wasClosed = await SqlKeyStatements.OpenAsync(connection, cancellationToken).ConfigureAwait(false);
        try {
            var command = SqlKeyStatements.CreateCommand(connection, session,
                tenant is null ? T.ArchiveTexts.Purge : T.ArchiveTexts.Purge + tenant.Column.Predicate);
            await using (command.ConfigureAwait(false)) {
                var before = command.CreateParameter();
                before.ParameterName = SqlArchiveTexts.ArchivedBeforeParameter;
                before.Value = archivedBefore.ToUniversalTime();
                command.Parameters.Add(before);
                tenant?.Apply(command);
                return await command.RunNonQueryAsync(session, cancellationToken).ConfigureAwait(false);
            }
        }
        finally {
            if (wasClosed) await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Moves the live rows <paramref name="predicate"/> selects into the archive table; answers how many.</summary>
    internal static async ValueTask<int> ArchiveWhereAsync<T>(
        ISqlStatementSession session, SqlStatement predicate, SqlArchiveStamp stamp, CancellationToken cancellationToken)
        where T : ISqlArchivableRecord<T> {
        ArgumentNullException.ThrowIfNull(session);
        EnsurePredicate(predicate);
        var tenant = SqlTenantRows.For<T>(session);
        predicate = Scoped(predicate, tenant);
        var connection = await session.ConnectionToRunAsync(cancellationToken).ConfigureAwait(false);
        var wasClosed = await SqlKeyStatements.OpenAsync(connection, cancellationToken).ConfigureAwait(false);
        try {
            return await MoveAsync(connection, session, (Predicate: predicate, Stamp: stamp),
                static (command, state, step) => {
                    var texts = T.ArchiveTexts;
                    var statement = step switch {
                        Step.Move => Compose(texts.ArchiveWherePrefix, state.Predicate, texts.ArchiveWhereSuffix),
                        Step.Copy => Compose(texts.CopyToArchiveWherePrefix, state.Predicate, null),
                        _ => Compose(texts.DeleteWherePrefix, state.Predicate, null)
                    };
                    statement.ApplyTo(command);
                    if (step != Step.Delete) BindStamp(command, state.Stamp);
                }, cancellationToken, tenant).ConfigureAwait(false);
        }
        finally {
            if (wasClosed) await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Moves the archived rows <paramref name="predicate"/> selects back into the live table; answers how many.</summary>
    internal static async ValueTask<int> RestoreWhereAsync<T>(
        ISqlStatementSession session, SqlStatement predicate, CancellationToken cancellationToken)
        where T : ISqlArchivableRecord<T> {
        ArgumentNullException.ThrowIfNull(session);
        EnsurePredicate(predicate);
        var tenant = SqlTenantRows.For<T>(session);
        predicate = Scoped(predicate, tenant);
        var connection = await session.ConnectionToRunAsync(cancellationToken).ConfigureAwait(false);
        var wasClosed = await SqlKeyStatements.OpenAsync(connection, cancellationToken).ConfigureAwait(false);
        try {
            return await MoveAsync(connection, session, predicate, static (command, state, step) => {
                var texts = T.ArchiveTexts;
                var statement = step switch {
                    Step.Move => Compose(texts.RestoreWherePrefix, state, texts.RestoreWhereSuffix),
                    Step.Copy => Compose(texts.CopyFromArchiveWherePrefix, state, null),
                    _ => Compose(texts.DeleteArchivedWherePrefix, state, null)
                };
                statement.ApplyTo(command);
            }, cancellationToken, tenant).ConfigureAwait(false);
        }
        finally {
            if (wasClosed) await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    private static void EnsurePredicate(SqlStatement predicate) {
        ArgumentNullException.ThrowIfNull(predicate);
        // Built before anything is sent: a statement that cannot build fails without touching the database, and an
        // empty predicate would move every row of the table.
        if (string.IsNullOrWhiteSpace(predicate.Text))
            throw new ArgumentException(
                "An archive or restore by predicate needs a predicate; an empty one would move every row.",
                nameof(predicate));
    }

    // The caller's predicate of a tenant-scoped record, in parentheses and followed by the tenant predicate.
    private static SqlStatement Scoped(SqlStatement predicate, SqlTenantStamp? tenant) {
        return tenant is null
            ? predicate
            : SqlStatement.Verbatim("(") + predicate + SqlStatement.Verbatim(")" + tenant.Column.Predicate);
    }

    private static SqlStatement Compose(string prefix, SqlStatement predicate, string? suffix) {
        var statement = SqlStatement.Verbatim(prefix) + predicate;
        return suffix is null ? statement : statement + SqlStatement.Verbatim(suffix);
    }

    /// <summary>
    /// One move: on PostgreSQL its one statement; elsewhere the copy and, when it copied a row, the delete, in the
    /// session's transaction or in one of their own. Answers how many rows the move or the copy wrote.
    /// </summary>
    private static async ValueTask<int> MoveAsync<TState>(
        DbConnection connection, ISqlStatementSession session, TState state, Action<DbCommand, TState, Step> prepare,
        CancellationToken cancellationToken, SqlTenantStamp? tenant = null) {
        if (SqlProviderDetection.IsNpgsql(connection))
            return await RunAsync(connection, session, session.CurrentTransaction, state, prepare, Step.Move,
                    cancellationToken, tenant)
                .ConfigureAwait(false);

        var ambient = session.CurrentTransaction;
        var own = ambient is null
            ? await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false)
            : null;
        try {
            var transaction = ambient ?? own;
            var copied = await RunAsync(connection, session, transaction, state, prepare, Step.Copy, cancellationToken,
                    tenant)
                .ConfigureAwait(false);
            if (copied > 0)
                await RunAsync(connection, session, transaction, state, prepare, Step.Delete, cancellationToken, tenant)
                    .ConfigureAwait(false);

            if (own is not null) await own.CommitAsync(cancellationToken).ConfigureAwait(false);

            return copied;
        }
        catch {
            if (own is not null) await own.RollbackAsync(CancellationToken.None).ConfigureAwait(false);

            throw;
        }
        finally {
            if (own is not null) await own.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async ValueTask<int> RunAsync<TState>(
        DbConnection connection, ISqlStatementSession session, DbTransaction? transaction, TState state,
        Action<DbCommand, TState, Step> prepare, Step step, CancellationToken cancellationToken, SqlTenantStamp? tenant) {
        var command = connection.CreateCommand();
        await using (command.ConfigureAwait(false)) {
            if (transaction is not null) command.Transaction = transaction;
            prepare(command, state, step);
            tenant?.Apply(command);
            SqlCommandListeners.Notify(command);
            return await command.RunNonQueryAsync(session, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Adds <c>@archived_at</c> (in UTC) and <c>@archived_by</c> (text, or null).</summary>
    public static void BindStamp(DbCommand command, SqlArchiveStamp stamp) {
        var at = command.CreateParameter();
        at.ParameterName = SqlArchiveTexts.ArchivedAtColumn;
        at.Value = stamp.ArchivedAt.ToUniversalTime();
        command.Parameters.Add(at);

        var by = command.CreateParameter();
        by.ParameterName = SqlArchiveTexts.ArchivedByColumn;
        by.DbType = DbType.String;
        by.Value = (object?)stamp.ArchivedBy ?? DBNull.Value;
        command.Parameters.Add(by);
    }
}
