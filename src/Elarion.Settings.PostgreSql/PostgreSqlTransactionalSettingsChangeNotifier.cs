using Elarion.Settings.Sql;
using Elarion.Sql;

namespace Elarion.Settings.PostgreSql;

/// <summary>
/// The <see cref="ISqlSettingsChangeNotifier"/> for the PostgreSQL change source: issues <c>pg_notify</c>
/// <b>on the write's own session</b> when that session is on the database the listeners listen on, so PostgreSQL's
/// transactional notification semantics apply — a write inside the unit of work is announced only when its
/// transaction commits, and never announced on rollback (nor after a rollback to a savepoint taken before it). With
/// this backend every successful settings write reaches every node's watchers.
/// </summary>
/// <remarks>
/// <para>
/// The listeners listen on the tenant catalog, which on a host with one database is that database: there the scope's
/// <see cref="ISqlCatalogSession"/> is the write's session. Under a store per tenant the write's session is the tenant
/// store's, a database whose notifications no node hears (ADR-0166). Such a write is handed to the in-process
/// notifier, which announces it once the write's session commits (dropped on a rollback, and on a rollback to a
/// savepoint taken before it) through the <see cref="ISettingsChangePublisher"/>, the PostgreSQL change source, whose
/// <c>pg_notify</c> runs on its own connection to the catalog. That announcement follows the commit instead of being
/// part of it: a node that stops in between loses it, as an in-process announcement is lost.
/// </para>
/// <para>Scoped: it compares the write's session with the scope's catalog session.</para>
/// </remarks>
internal sealed class PostgreSqlTransactionalSettingsChangeNotifier(
    PostgreSqlSettingsChangeOptions options,
    SessionSettingsChangeNotifier afterCommit,
    ISqlCatalogSession? catalog) : ISqlSettingsChangeNotifier {
    /// <inheritdoc />
    public async ValueTask NotifyAsync(
        ISqlSession session,
        SettingsScope scope,
        string key,
        CancellationToken cancellationToken) {
        if (!IsListenedDatabase(session)) {
            await afterCommit.NotifyAsync(session, scope, key, cancellationToken).ConfigureAwait(false);
            return;
        }

        var payload = PostgreSqlSettingsChangePayload.Serialize(scope, key);
        await session.ExecuteAsync($"SELECT pg_notify({options.ChannelName}, {payload})", cancellationToken)
            .ConfigureAwait(false);
    }

    // On a host with one database, and on an instance per tenant, the catalog session is the scope's session itself.
    // A host without a catalog session registered is a host with one database.
    private bool IsListenedDatabase(ISqlSession session) {
        return catalog is null || ReferenceEquals(catalog, session);
    }
}
