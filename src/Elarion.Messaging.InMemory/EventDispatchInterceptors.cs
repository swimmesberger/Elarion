using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Elarion.Messaging.InMemory;

/// <summary>
/// Reports a transaction an EF Core context runs itself to the scope's integration-event buffer: its start, so events
/// published inside it are held; its commit, which flushes them; its rollback or failed commit, which drops them; and its
/// savepoints, so a rollback to a savepoint drops exactly the events published after it.
/// </summary>
/// <remarks>
/// A context that is not on the SQL session (<c>AddDbContext</c>), or <c>Database.BeginTransaction</c> on any context,
/// runs such a transaction; the session never sees it, so these callbacks are the only report of it. A context enlisted
/// in the session uses the session's transaction and replays its end and its savepoints through these callbacks: the
/// replay reports no start, and the buffer, which takes part in the session itself, ignores it (see
/// <see cref="EventDispatchScope"/>).
/// </remarks>
internal sealed class EventDispatchTransactionInterceptor(EventDispatchScope scope) : DbTransactionInterceptor {
    /// <inheritdoc />
    public override DbTransaction TransactionStarted(
        DbConnection connection, TransactionEndEventData eventData, DbTransaction result) {
        scope.ContextTransactionStarted();
        return result;
    }

    /// <inheritdoc />
    public override ValueTask<DbTransaction> TransactionStartedAsync(
        DbConnection connection,
        TransactionEndEventData eventData,
        DbTransaction result,
        CancellationToken cancellationToken = default) {
        scope.ContextTransactionStarted();
        return ValueTask.FromResult(result);
    }

    /// <inheritdoc />
    public override async Task TransactionCommittedAsync(
        DbTransaction transaction,
        TransactionEndEventData eventData,
        CancellationToken cancellationToken = default) {
        // Not the caller's token: the transaction has committed, so cancelling now must not lose its events.
        await scope.ContextTransactionCommittedAsync().ConfigureAwait(false);
    }

    /// <inheritdoc />
    public override void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData) {
        scope.ContextTransactionCommitted();
    }

    /// <inheritdoc />
    public override Task TransactionRolledBackAsync(
        DbTransaction transaction,
        TransactionEndEventData eventData,
        CancellationToken cancellationToken = default) {
        scope.ContextTransactionRolledBack();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public override void TransactionRolledBack(DbTransaction transaction, TransactionEndEventData eventData) {
        scope.ContextTransactionRolledBack();
    }

    /// <inheritdoc />
    /// <remarks>A failed commit or rollback ends the transaction without a commit.</remarks>
    public override Task TransactionFailedAsync(
        DbTransaction transaction,
        TransactionErrorEventData eventData,
        CancellationToken cancellationToken = default) {
        scope.ContextTransactionRolledBack();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public override void TransactionFailed(DbTransaction transaction, TransactionErrorEventData eventData) {
        scope.ContextTransactionRolledBack();
    }

    /// <inheritdoc />
    public override void CreatedSavepoint(DbTransaction transaction, TransactionEventData eventData) {
        scope.PushSavepoint();
    }

    /// <inheritdoc />
    public override Task CreatedSavepointAsync(
        DbTransaction transaction,
        TransactionEventData eventData,
        CancellationToken cancellationToken = default) {
        scope.PushSavepoint();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public override void RolledBackToSavepoint(DbTransaction transaction, TransactionEventData eventData) {
        scope.RollbackToSavepoint();
    }

    /// <inheritdoc />
    public override Task RolledBackToSavepointAsync(
        DbTransaction transaction,
        TransactionEventData eventData,
        CancellationToken cancellationToken = default) {
        scope.RollbackToSavepoint();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public override void ReleasedSavepoint(DbTransaction transaction, TransactionEventData eventData) {
        scope.ReleaseSavepoint();
    }

    /// <inheritdoc />
    public override Task ReleasedSavepointAsync(
        DbTransaction transaction,
        TransactionEventData eventData,
        CancellationToken cancellationToken = default) {
        scope.ReleaseSavepoint();
        return Task.CompletedTask;
    }
}
