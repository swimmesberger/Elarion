using System.Runtime.CompilerServices;
using Elarion.Abstractions.Coordination;

namespace Elarion.Sql;

/// <summary>
/// Transaction-scoped advisory locks on the SQL session, under the names and with the contract of the EF Core helpers
/// (<c>db.AdvisoryLockAsync</c>): a lock on <c>(scope, key)</c> serializes every transaction that asks for the same
/// pair, and is held until the session's transaction commits or rolls back. The row lock is a mode on the find by key
/// a <c>[SqlRecord]</c> with <c>[SqlKey]</c> generates: <c>FindAsync(Order.ByKey(id), RowLockMode.NoKeyUpdate, ct)</c>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Default to the database's own guarantees</b>: a version (<c>[SqlVersion]</c>), a constraint, <c>ON CONFLICT</c>.
/// Reach for a lock when a rule spans rows nothing else can hold (a sum, an overlap, a limit across a set), or when no
/// row exists yet to lock, and keep it on the narrowest key.
/// </para>
/// <para>
/// <b>PostgreSQL</b>: <c>pg_advisory_xact_lock(hashtextextended('scope:key', 0))</c>, the one key scheme of
/// <see cref="AdvisoryLockKey"/>, shared with the EF Core helpers and the framework, whose <c>elarion.</c> scopes are
/// reserved. A wait ends with the unit of work's lock timeout and is answered <c>concurrency.locked</c>.
/// </para>
/// <para>
/// <b>SQLite</b> has one writer and no locks of its own. A command's unit of work begins as a write transaction there
/// (<c>BEGIN IMMEDIATE</c>), so two commands never interleave, and the lock is held by the transaction itself: the call
/// checks that the session has a write transaction and runs nothing more (ADR-0151).
/// </para>
/// <para>
/// Every call refuses to run outside a transaction, where the lock would end with its own statement, and on a provider
/// other than PostgreSQL and SQLite, so a lock never silently protects nothing.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// // No row to lock (the account may not exist yet): lock the key, then check and insert.
/// await sql.AdvisoryLockAsync("billing-account", command.AccountNumber, ct);
///
/// if (!await sql.TryAdvisoryLockAsync("statement-run", command.PeriodKey, ct))
///     return AppError.Conflict("A statement run for this period is already in progress.");
/// </code>
/// </example>
public static class SqlSessionLockExtensions {
    /// <summary>
    /// Takes the transaction-scoped advisory lock on <c>(<paramref name="scope"/>, <paramref name="key"/>)</c>, waiting
    /// for a holder in another transaction. The scope names what is serialized (<c>"billing-account"</c>) and the key
    /// which one (usually an id).
    /// </summary>
    /// <exception cref="ArgumentException">The scope is empty, contains <c>:</c>, or starts with the reserved <c>elarion.</c>.</exception>
    /// <exception cref="InvalidOperationException">The session has no transaction, or, on SQLite, one at
    /// <c>ReadUncommitted</c>, which is not a write transaction.</exception>
    /// <exception cref="NotSupportedException">The database is neither PostgreSQL nor SQLite.</exception>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    public static async ValueTask AdvisoryLockAsync(
        this ISqlStatementSession session, string scope, string key, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(session);
        var text = AdvisoryLockKey.Text(scope, key);
        if (SqlSessionLocking.EnsureLockable(session) != SqlLockDialect.PostgreSql) return;

        await LockAsync(session, text, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Takes the advisory locks of <see cref="AdvisoryLockAsync"/> on <paramref name="scope"/> and each of
    /// <paramref name="keys"/>, each once and in ordinal order of the key, waiting for each holder in turn.
    /// </summary>
    /// <remarks>
    /// The fixed order is what makes several locks safe: two transactions that take overlapping sets in different orders
    /// can each wait for the other, a deadlock PostgreSQL breaks by failing one of them. Take every set of several keys
    /// of a scope through this method; a command that needs keys of several scopes takes the scopes in one fixed order,
    /// the same in every command. One statement runs per key.
    /// </remarks>
    /// <example>
    /// <code>
    /// await sql.AdvisoryLockAllAsync("invoice-family", familyIds.Select(id => id.ToString()), ct);
    /// </code>
    /// </example>
    /// <exception cref="ArgumentException">The scope is empty, contains <c>:</c>, or starts with the reserved <c>elarion.</c>.</exception>
    /// <exception cref="InvalidOperationException">The session has no transaction, or, on SQLite, one at
    /// <c>ReadUncommitted</c>.</exception>
    /// <exception cref="NotSupportedException">The database is neither PostgreSQL nor SQLite.</exception>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    public static async ValueTask AdvisoryLockAllAsync(
        this ISqlStatementSession session, string scope, IEnumerable<string> keys, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(keys);
        // Every key shares the scope prefix, so ordering the texts orders the keys; an empty set still checks the scope.
        var texts = keys
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .Select(key => AdvisoryLockKey.Text(scope, key))
            .ToList();
        if (texts.Count == 0) AdvisoryLockKey.Text(scope, string.Empty);
        if (SqlSessionLocking.EnsureLockable(session) != SqlLockDialect.PostgreSql) return;

        foreach (var text in texts)
            await LockAsync(session, text, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Tries the advisory lock of <see cref="AdvisoryLockAsync"/> without waiting: <see langword="true"/> when this
    /// transaction now holds it (or already did), <see langword="false"/> when another transaction does. On SQLite
    /// always <see langword="true"/>: no other writer can hold it while this transaction holds the write lock.
    /// </summary>
    /// <exception cref="ArgumentException">The scope is empty, contains <c>:</c>, or starts with the reserved <c>elarion.</c>.</exception>
    /// <exception cref="InvalidOperationException">The session has no transaction, or, on SQLite, one at
    /// <c>ReadUncommitted</c>.</exception>
    /// <exception cref="NotSupportedException">The database is neither PostgreSQL nor SQLite.</exception>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public static async ValueTask<bool> TryAdvisoryLockAsync(
        this ISqlStatementSession session, string scope, string key, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(session);
        var text = AdvisoryLockKey.Text(scope, key);
        if (SqlSessionLocking.EnsureLockable(session) != SqlLockDialect.PostgreSql) return true;

        var connection = await session.GetConnectionAsync(cancellationToken).ConfigureAwait(false);
        var command = SqlSessionLocking.AdvisoryCommand(
            connection, session.CurrentTransaction!, SqlSessionLocking.TryAdvisoryLock, text);
        await using (command.ConfigureAwait(false)) {
            return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
        }
    }

    internal static async ValueTask LockAsync(ISqlStatementSession session, string text, CancellationToken cancellationToken) {
        var connection = await session.GetConnectionAsync(cancellationToken).ConfigureAwait(false);
        var command = SqlSessionLocking.AdvisoryCommand(
            connection, session.CurrentTransaction!, SqlSessionLocking.AdvisoryLock, text);
        await using (command.ConfigureAwait(false)) {
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
