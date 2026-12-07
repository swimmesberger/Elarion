using Elarion.Settings.Sql;
using Elarion.Sql;

namespace Elarion.Settings.PostgreSql;

/// <summary>
/// The <see cref="ISqlSettingsChangeNotifier"/> for the PostgreSQL change source: issues <c>pg_notify</c>
/// <b>on the write's own session</b>, so PostgreSQL's transactional notification semantics apply — a write
/// inside the unit of work is announced only when its transaction commits, and never announced on rollback (nor
/// after a rollback to a savepoint taken before it). With this backend every successful settings write reaches
/// every node's watchers, commit-gated by the database itself.
/// </summary>
/// <remarks>
/// The session must target the same PostgreSQL database the change listener is connected to — true by
/// construction when the settings table and the change source share the application's database.
/// </remarks>
internal sealed class PostgreSqlTransactionalSettingsChangeNotifier(
    PostgreSqlSettingsChangeOptions options) : ISqlSettingsChangeNotifier {
    /// <inheritdoc />
    public async ValueTask NotifyAsync(
        ISqlSession session,
        SettingsScope scope,
        string key,
        CancellationToken cancellationToken) {
        var payload = PostgreSqlSettingsChangePayload.Serialize(scope, key);
        await session.ExecuteAsync($"SELECT pg_notify({options.ChannelName}, {payload})", cancellationToken)
            .ConfigureAwait(false);
    }
}
