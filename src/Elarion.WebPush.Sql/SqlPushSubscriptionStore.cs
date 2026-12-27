using Elarion.Sql;
using Elarion.Sql.Stores;
using Elarion.WebPush.Sql.Migrations;

namespace Elarion.WebPush.Sql;

/// <summary>
/// The durable <see cref="IPushSubscriptionStore"/>, written once against the scope's <see cref="ISqlSession"/>
/// (ADR-0145): inside a unit of work (a command handler) a subscribe, an unsubscribe or a dead-subscription cleanup
/// joins the transaction and commits or rolls back with the caller's other writes, whether they went through the
/// session or through an EF Core context enlisted in it; outside one it commits on its own. A second connection would
/// not just break that atomicity — on SQLite, whose single write lock the caller's open transaction already holds, its
/// write would wait for that lock until the busy timeout.
/// </summary>
/// <remarks>
/// The upsert is one guarded <c>INSERT … ON CONFLICT (endpoint) DO UPDATE … WHERE</c>, which PostgreSQL and SQLite
/// both run. Like the session, the store is not safe for concurrent use; the sender calls it sequentially.
/// </remarks>
internal sealed class SqlPushSubscriptionStore(ISqlSession session) : IPushSubscriptionStore {
    /// <inheritdoc />
    public async ValueTask<bool> UpsertAsync(PushSubscription subscription,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(subscription);
        var id = await IdAsync(Guid.CreateVersion7(), cancellationToken).ConfigureAwait(false);
        var userAgent = string.IsNullOrEmpty(subscription.UserAgent) ? null : subscription.UserAgent;
        var created = subscription.CreatedAt.ToUniversalTime();
        var lastSeen = subscription.LastSeenAt.ToUniversalTime();

        // One statement, so a device re-subscribing under another account (same endpoint) reassigns the row
        // atomically instead of colliding on the unique endpoint index. The id and — for the same owner — the
        // creation time survive; a new owner restarts the creation time.
        // The WHERE guards the takeover inside that statement, so no check-then-act race exists: only the owner, or a
        // caller presenting the stored auth secret (the same browser under another account), updates the row; any
        // other conflict updates nothing and the statement reports zero rows. Under READ COMMITTED a concurrent insert
        // of the same endpoint waits on the unique index and evaluates the WHERE against the committed winner. The
        // auth comparison is plain equality, not constant-time; IPushSubscriptionStore.UpsertAsync documents why that
        // is acceptable.
        var affected = await session.ExecuteAsync(
                $"""
                 INSERT INTO elarion_push_subscriptions AS existing
                     (id, endpoint, p256dh, auth, user_id, user_agent, created_on_utc, last_seen_on_utc)
                 VALUES ({id}, {subscription.Endpoint}, {subscription.P256dh}, {subscription.Auth},
                         {subscription.UserId}, {userAgent}, {created}, {lastSeen})
                 ON CONFLICT (endpoint) DO UPDATE SET
                     p256dh = EXCLUDED.p256dh,
                     auth = EXCLUDED.auth,
                     created_on_utc = CASE WHEN existing.user_id = EXCLUDED.user_id
                         THEN existing.created_on_utc ELSE EXCLUDED.created_on_utc END,
                     user_id = EXCLUDED.user_id,
                     user_agent = EXCLUDED.user_agent,
                     last_seen_on_utc = EXCLUDED.last_seen_on_utc
                 WHERE existing.user_id = EXCLUDED.user_id OR existing.auth = EXCLUDED.auth
                 """, cancellationToken)
            .ConfigureAwait(false);
        return affected > 0;
    }

    /// <inheritdoc />
    public async ValueTask<bool> RemoveAsync(string endpoint, string? userId = null,
        CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrEmpty(endpoint);
        var removed = userId is null
            ? await session.ExecuteAsync(
                    $"DELETE FROM elarion_push_subscriptions WHERE endpoint = {endpoint}", cancellationToken)
                .ConfigureAwait(false)
            : await session.ExecuteAsync(
                    $"DELETE FROM elarion_push_subscriptions WHERE endpoint = {endpoint} AND user_id = {userId}",
                    cancellationToken)
                .ConfigureAwait(false);
        return removed > 0;
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<PushSubscription>> ListByUsersAsync(IReadOnlyCollection<string> userIds,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(userIds);
        if (userIds.Count == 0) return [];

        var owners = userIds.Distinct(StringComparer.Ordinal).ToList();
        var rows = await session.QueryAsync<PushSubscriptionRow>(
                $"{PushSubscriptionRow.Select} WHERE user_id IN {owners}", cancellationToken)
            .ConfigureAwait(false);
        return rows.ConvertAll(static row => row.ToSubscription());
    }

    /// <summary>The subscription of the id, or <see langword="null"/> when it is gone or not <paramref name="userId"/>'s.</summary>
    public async ValueTask<PushSubscription?> FindAsync(Guid id, string userId, CancellationToken cancellationToken) {
        var stored = await IdAsync(id, cancellationToken).ConfigureAwait(false);
        var row = await session.QuerySingleOrDefaultAsync<PushSubscriptionRow>(
                $"{PushSubscriptionRow.Select} WHERE id = {stored} AND user_id = {userId}", cancellationToken)
            .ConfigureAwait(false);
        return row?.ToSubscription();
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<string>> ListSubscribedUserIdsAsync(IReadOnlyCollection<string>? among = null,
        CancellationToken cancellationToken = default) {
        List<string> ids;
        if (among is null) {
            ids = await session.QueryValuesAsync<string>(
                    $"SELECT DISTINCT user_id FROM elarion_push_subscriptions", cancellationToken)
                .ConfigureAwait(false);
        }
        else {
            if (among.Count == 0) return [];

            var owners = among.Distinct(StringComparer.Ordinal).ToList();
            ids = await session.QueryValuesAsync<string>(
                    $"SELECT DISTINCT user_id FROM elarion_push_subscriptions WHERE user_id IN {owners}",
                    cancellationToken)
                .ConfigureAwait(false);
        }

        // Ordinal order is applied in memory: a database collation would order differently per provider.
        ids.Sort(StringComparer.Ordinal);
        return ids;
    }

    // The id as each database stores it: a uuid on PostgreSQL; on SQLite the upper-case text EF Core wrote, so the
    // rows of a table taken over from an EF Core model and the rows written here look alike.
    private async ValueTask<object> IdAsync(Guid id, CancellationToken cancellationToken) {
        var connection = await session.GetConnectionAsync(cancellationToken).ConfigureAwait(false);
        return StoreDatabase.PostgreSqlOrSqlite(connection, WebPushMigrations.StoreName) is StoreProvider.Sqlite
            ? id.ToString("D").ToUpperInvariant()
            : id;
    }
}
