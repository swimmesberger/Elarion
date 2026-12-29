using System.Data.Common;
using Elarion.Abstractions.Idempotency;
using Elarion.Sql;

namespace Elarion.Idempotency.PostgreSql;

/// <summary>
/// The durable <see cref="IIdempotencyStore"/>, written once against the scope's <see cref="ISqlSession"/> (ADR-0145):
/// the claim runs in the unit of work's transaction, so the key row commits with the handler's writes whether they went
/// through the session or through an EF Core context enlisted in it (ADR-0142).
/// </summary>
/// <remarks>
/// The claim is an <c>INSERT … ON CONFLICT DO NOTHING</c>. The <c>ON CONFLICT</c> form never raises a
/// unique-violation, so the transaction is not poisoned: one affected row is the claim, none means the key already
/// completed (read it and replay), and a PostgreSQL <c>lock_timeout</c> (<c>55P03</c>) while blocked on an in-flight
/// duplicate means "in progress" (409). The unique constraint itself serializes concurrent duplicates across nodes —
/// no external lock.
/// </remarks>
internal sealed partial class PostgreSqlIdempotencyStore(ISqlSession session, TimeProvider timeProvider)
    : IIdempotencyStore {
    private const string PostgresLockNotAvailable = "55P03";

    /// <inheritdoc />
    public async ValueTask<IdempotencyBeginResult> TryBeginAsync(
        IdempotencyStoreKey key,
        string fingerprint,
        IdempotencyConflictBehavior conflictBehavior,
        CancellationToken ct) {
        var scope = MapScope(key.Scope);
        var now = timeProvider.GetUtcNow();

        int inserted;
        try {
            inserted = await ClaimAsync(InsertPending(key.Operation, scope, key.Owner, key.Key, fingerprint, now), ct)
                .ConfigureAwait(false);
        }
        catch (DbException ex) when (ex.SqlState == PostgresLockNotAvailable) {
            // Blocked on an in-flight duplicate past the lock timeout (Conflict mode) — the winner is running.
            return IdempotencyBeginResult.InProgress();
        }

        if (inserted == 1) return IdempotencyBeginResult.Began();

        // Zero rows: the key already exists and is committed — a pending marker never commits in the
        // single-transaction model, so an existing row is a completed outcome to replay.
        var existing = await session
            .FindAsync(IdempotencyKeyRow.ByKey(key.Operation, scope, key.Owner, key.Key), ct)
            .ConfigureAwait(false);

        if (existing is not { Completed: true })
            // Raced with a concurrent purge/abandon of the same key; let the caller retry as a conflict.
            return IdempotencyBeginResult.InProgress();

        if (fingerprint.Length > 0 && !string.Equals(existing.Fingerprint, fingerprint, StringComparison.Ordinal))
            return IdempotencyBeginResult.FingerprintMismatch();

        return IdempotencyBeginResult.Replay(existing.Payload ?? string.Empty, existing.IsFailure);
    }

    /// <inheritdoc />
    public async ValueTask CompleteAsync(
        IdempotencyStoreKey key,
        string payload,
        bool isFailure,
        TimeSpan retention,
        CancellationToken ct) {
        var scope = MapScope(key.Scope);
        var now = timeProvider.GetUtcNow();
        // A permanent key has no expiry; the purge skips rows without one.
        DateTimeOffset? expiresOnUtc = retention == Timeout.InfiniteTimeSpan ? null : now + retention;

        await session.RunAsync(
                CompletePending(key.Operation, scope, key.Owner, key.Key, payload, isFailure, now, expiresOnUtc), ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask AbandonAsync(IdempotencyStoreKey key, CancellationToken ct) {
        // The pending marker lives in the ambient transaction; rolling the unit of work back discards it, so
        // there is nothing to do here.
        return default;
    }

    /// <inheritdoc />
    public async ValueTask<int> PurgeCompletedAsync(DateTimeOffset olderThanUtc, CancellationToken ct) =>
        await session.RunAsync(DeleteExpired(olderThanUtc), ct).ConfigureAwait(false);

    // The unit of work applied the short idempotency lock_timeout (SET LOCAL) so only the claim fast-fails/bounds its wait on
    // a concurrent duplicate's row. That timeout must not govern the handler's business statements — an ordinary hot-row wait
    // inside the handler would otherwise surface as 55P03 (a 500). So the claim takes the way back to the session default for
    // the rest of the transaction with it: in one round trip, and after it, as the statements of a batch run in order.
    private async ValueTask<int> ClaimAsync(SqlQuery<int> insert, CancellationToken ct) {
        if (session.CurrentTransaction is null) return await session.RunAsync(insert, ct).ConfigureAwait(false);

        var batch = session.CreateBatch();
        var inserted = batch.Add(insert);
        batch.Add(ResetLockTimeout());
        await batch.RunAsync(ct).ConfigureAwait(false);
        return inserted.Value;
    }

    [SqlQuery("""
        INSERT INTO elarion_idempotency_keys
            (operation, scope, owner, key, fingerprint, completed, is_failure, created_on_utc, version)
        VALUES (@operation, @scope, @owner, @key, @fingerprint, false, false, @now, 1)
        ON CONFLICT (operation, scope, owner, key) DO NOTHING
        """)]
    private static partial SqlQuery<int> InsertPending(
        string operation, string scope, string owner, string key, string fingerprint, DateTimeOffset now);

    [SqlQuery("SET LOCAL lock_timeout TO DEFAULT")]
    private static partial SqlQuery ResetLockTimeout();

    [SqlQuery("""
        UPDATE elarion_idempotency_keys
        SET completed = true, payload = @payload, is_failure = @isFailure, completed_on_utc = @now,
            expires_on_utc = @expiresOnUtc, version = version + 1
        WHERE operation = @operation AND scope = @scope AND owner = @owner AND key = @key AND NOT completed
        """)]
    private static partial SqlQuery<int> CompletePending(
        string operation, string scope, string owner, string key, string payload, bool isFailure, DateTimeOffset now,
        DateTimeOffset? expiresOnUtc);

    [SqlQuery("""
        DELETE FROM elarion_idempotency_keys
        WHERE completed AND expires_on_utc IS NOT NULL AND expires_on_utc < @olderThanUtc
        """)]
    private static partial SqlQuery<int> DeleteExpired(DateTimeOffset olderThanUtc);

    private static string MapScope(IdempotencyScope scope) {
        return scope switch {
            IdempotencyScope.CurrentUser => "user",
            IdempotencyScope.Consumer => "consumer",
            _ => "global"
        };
    }
}
