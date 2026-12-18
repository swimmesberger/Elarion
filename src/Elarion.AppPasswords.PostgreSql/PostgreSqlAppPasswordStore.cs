using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.AppPasswords.PostgreSql;

/// <summary>
/// The durable <see cref="IAppPasswordStore"/>, written once against the SQL session (ADR-0145): every call runs on a
/// session of its own on the host's <see cref="ISqlCatalogDatabase"/> (the catalog, on a store per tenant: ADR-0160),
/// outside any request's unit of work, as the EF Core store it replaces did on a scope of its own. Issuing and revoking
/// a credential is not part of the business transaction of the request that asked for it, and an authentication lookup
/// happens before any unit of work begins.
/// </summary>
/// <remarks>
/// The per-user cap holds across nodes: the removal of the user's expired passwords, the count and the insert run in one
/// transaction under a transaction-scoped advisory lock on the user, so two concurrent creations for one user cannot both
/// pass the cap. The last-use write is
/// conditional on the stored value being older than the throttle interval, so a node with a stale read writes nothing.
/// </remarks>
internal sealed class PostgreSqlAppPasswordStore(IServiceScopeFactory scopeFactory) : IAppPasswordStore {
    /// <summary>The text of the per-user advisory lock the cap is checked under.</summary>
    internal static string UserLockKey(string userId) {
        return "elarion.app_passwords:" + userId;
    }

    /// <inheritdoc />
    public async ValueTask<bool> TryAddAsync(AppPasswordRecord record, int maxPerUser,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(record);
        await using var scope = scopeFactory.CreateAsyncScope();
        await using var transaction = await Database(scope).BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);

        var lockKey = UserLockKey(record.UserId);
        await transaction.ExecuteAsync($"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))",
                cancellationToken)
            .ConfigureAwait(false);

        // Expired passwords make room (spec 0081, FR-005): removed here, where the user creates the next one, so the
        // table needs no job and keeps an expired password listed until then.
        await transaction.ExecuteAsync(
                $"DELETE FROM {AppPasswordRow.Table} WHERE user_id = {record.UserId} AND expires_at <= {record.CreatedAt}",
                cancellationToken)
            .ConfigureAwait(false);

        var held = await transaction.QueryValueAsync<long>(
                $"SELECT count(*) FROM {AppPasswordRow.Table} WHERE user_id = {record.UserId}", cancellationToken)
            .ConfigureAwait(false);
        if (held >= maxPerUser) return false; // disposing the transaction rolls it back

        await transaction.InsertAsync(new AppPasswordRow {
                Id = record.Id,
                UserId = record.UserId,
                Name = record.Name,
                Scope = record.Scope.Value,
                Hash = record.Hash,
                CreatedAt = record.CreatedAt,
                LastUsedAt = record.LastUsedAt,
                ExpiresAt = record.ExpiresAt
            }, cancellationToken)
            .ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<AppPasswordInfo>> ListAsync(string userId,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(userId);
        await using var scope = scopeFactory.CreateAsyncScope();
        await using var session = await Database(scope).OpenSessionAsync(cancellationToken).ConfigureAwait(false);
        var rows = await session.QueryAsync<AppPasswordRow>(
                $"{AppPasswordRow.Select} WHERE user_id = {userId} ORDER BY created_at, id", cancellationToken)
            .ConfigureAwait(false);
        return rows.Select(row => ToRecord(row, AppPasswordScope.Parse(row.Scope)).ToInfo()).ToArray();
    }

    /// <inheritdoc />
    public async ValueTask<bool> RemoveAsync(string userId, Guid id, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(userId);
        await using var scope = scopeFactory.CreateAsyncScope();
        await using var session = await Database(scope).OpenSessionAsync(cancellationToken).ConfigureAwait(false);
        var deleted = await session.ExecuteAsync(
                $"DELETE FROM {AppPasswordRow.Table} WHERE id = {id} AND user_id = {userId}", cancellationToken)
            .ConfigureAwait(false);
        return deleted > 0;
    }

    /// <inheritdoc />
    public async ValueTask<AppPasswordRecord?> FindByHashAsync(string hash,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(hash);
        await using var scope = scopeFactory.CreateAsyncScope();
        await using var session = await Database(scope).OpenSessionAsync(cancellationToken).ConfigureAwait(false);
        var row = await session.QueryFirstOrDefaultAsync<AppPasswordRow>(
                $"{AppPasswordRow.Select} WHERE hash = {hash}", cancellationToken)
            .ConfigureAwait(false);
        // A row whose scope this version cannot read never authenticates: fail closed rather than guess.
        return row is not null && AppPasswordScope.TryParse(row.Scope, out var parsed) ? ToRecord(row, parsed) : null;
    }

    /// <inheritdoc />
    public async ValueTask TouchAsync(Guid id, DateTimeOffset usedAt, DateTimeOffset staleBefore,
        CancellationToken cancellationToken = default) {
        await using var scope = scopeFactory.CreateAsyncScope();
        await using var session = await Database(scope).OpenSessionAsync(cancellationToken).ConfigureAwait(false);
        await session.ExecuteAsync(
                $"""
                 UPDATE {AppPasswordRow.Table} SET last_used_at = {usedAt}
                 WHERE id = {id} AND (last_used_at IS NULL OR last_used_at < {staleBefore})
                 """,
                cancellationToken)
            .ConfigureAwait(false);
    }

    // The catalog, resolved per call: on a store per tenant it belongs to no tenant (ADR-0160).
    private static ISqlCatalogDatabase Database(AsyncServiceScope scope) {
        return scope.ServiceProvider.GetRequiredService<ISqlCatalogDatabase>();
    }

    private static AppPasswordRecord ToRecord(AppPasswordRow row, AppPasswordScope scope) {
        return new AppPasswordRecord {
            Id = row.Id,
            UserId = row.UserId,
            Name = row.Name,
            Scope = scope,
            Hash = row.Hash,
            CreatedAt = row.CreatedAt,
            LastUsedAt = row.LastUsedAt,
            ExpiresAt = row.ExpiresAt
        };
    }
}
