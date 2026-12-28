using System.Transactions;
using Elarion.Sql;

namespace Elarion.Settings.Sql;

/// <summary>
/// How the SQL settings store announces a successful write. Called once per successful create, update or remove, with
/// the session the write ran on, so an implementation can commit-gate the announcement on the write's transaction.
/// </summary>
/// <remarks>
/// The default publishes through the in-process <see cref="ISettingsChangePublisher"/>: at once for a write outside a
/// transaction, after the unit of work commits for a write inside one (dropped on rollback and on a rollback to a
/// savepoint taken before the write). A backend-aware change source replaces it: the PostgreSQL <c>LISTEN/NOTIFY</c>
/// source (<c>AddElarionPostgreSqlSettingsChanges</c>) issues <c>pg_notify</c> on the session, in the write's own
/// transaction, so the database delivers the notification on commit and to every node.
/// </remarks>
public interface ISqlSettingsChangeNotifier {
    /// <summary>
    /// The service key of the default notifier, for a backend that leaves some writes to it: the announcement in process, after
    /// the unit of work committed.
    /// </summary>
    public const string InProcess = "elarion:settings:in-process";

    /// <summary>Announces that <paramref name="key"/> in <paramref name="scope"/> changed, through the write's session.</summary>
    /// <param name="session">The session the write ran on; its transaction, when one is open, holds the write.</param>
    /// <param name="scope">The scope of the changed setting.</param>
    /// <param name="key">The changed key.</param>
    /// <param name="cancellationToken">Cancels the notification.</param>
    ValueTask NotifyAsync(ISqlSession session, SettingsScope scope, string key, CancellationToken cancellationToken);
}

/// <summary>
/// The default <see cref="ISqlSettingsChangeNotifier"/>: publishes in process, after the unit of work commits when the
/// write ran in one. Scoped, so it shares the scope's <see cref="SettingsChangeDispatch"/> buffer.
/// </summary>
internal sealed class SessionSettingsChangeNotifier(SettingsChangeDispatch dispatch, ISqlSessionEnlistment enlistment)
    : ISqlSettingsChangeNotifier {
    /// <inheritdoc />
    public ValueTask NotifyAsync(ISqlSession session, SettingsScope scope, string key,
        CancellationToken cancellationToken) {
        if (session.CurrentTransaction is not null) {
            // Inside the unit of work: defer until the session commits, so a rollback drops the notification rather
            // than announcing a phantom change. The dispatch follows the session's transaction as a participant.
            dispatch.EnlistIn(enlistment);
            dispatch.Defer(scope, key);
        }
        else if (Transaction.Current is { } ambient) {
            // Inside a System.Transactions ambient transaction (TransactionScope): the connection enlisted in it and
            // the write is not yet durable, though the session opened no transaction of its own. Announce on the
            // ambient transaction's completion instead: committed publishes, aborted drops.
            ambient.TransactionCompleted += (_, args) => {
                if (args.Transaction?.TransactionInformation.Status is TransactionStatus.Committed)
                    dispatch.PublishNow(scope, key);
            };
        }
        else {
            // No transaction: the statement committed on its own, so announce at once.
            dispatch.PublishNow(scope, key);
        }

        return ValueTask.CompletedTask;
    }
}
