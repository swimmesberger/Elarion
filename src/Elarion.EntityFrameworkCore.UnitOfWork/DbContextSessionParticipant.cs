using System.Data.Common;
using Elarion.Sql;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;

namespace Elarion.EntityFrameworkCore.UnitOfWork;

/// <summary>
/// An EF Core context enlisted in the scope's SQL session (ADR-0142). It uses the session's transaction while one is
/// open, saves its tracked changes before the session commits, and replays each end of the transaction and each
/// savepoint through its own <see cref="IDbContextTransaction"/> with the physical operation suppressed, so the
/// context's transaction interceptors observe what the session did and EF Core lets go of the transaction.
/// </summary>
internal sealed class DbContextSessionParticipant(DbContext context, SessionTransactionReplay replay)
    : ISqlSessionParticipant {
    public string? PendingChanges => context.ChangeTracker.HasChanges() ? context.GetType().Name : null;

    public void Join(DbTransaction transaction) {
        if (context.Database.CurrentTransaction?.GetDbTransaction() == transaction) return;

        context.Database.UseTransaction(transaction);
    }

    public async ValueTask FlushAsync(CancellationToken cancellationToken) {
        // A no-op when the handler saved already; otherwise the handler's changes commit with the transaction.
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask LeaveAsync(bool committed, CancellationToken cancellationToken) {
        if (context.Database.CurrentTransaction is not { } transaction) return;

        using (replay.Suppress()) {
            if (committed) await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            else await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public ValueTask ResetAsync(CancellationToken cancellationToken) {
        // The rollback left the failed run's entities tracked in their changed state; the next run reads them afresh.
        context.ChangeTracker.Clear();
        return ValueTask.CompletedTask;
    }

    public async ValueTask SavepointAsync(SqlSavepointAction action, string name, CancellationToken cancellationToken) {
        if (context.Database.CurrentTransaction is not { SupportsSavepoints: true } transaction) return;

        using (replay.Suppress()) {
            switch (action) {
                case SqlSavepointAction.Created:
                    await transaction.CreateSavepointAsync(name, cancellationToken).ConfigureAwait(false);
                    break;
                case SqlSavepointAction.RolledBackTo:
                    await transaction.RollbackToSavepointAsync(name, cancellationToken).ConfigureAwait(false);
                    break;
                case SqlSavepointAction.Released:
                    await transaction.ReleaseSavepointAsync(name, cancellationToken).ConfigureAwait(false);
                    break;
            }
        }
    }
}

/// <summary>
/// Keeps the transaction of a context on the SQL session in the session's hands (ADR-0303). It suppresses the physical
/// transaction operations EF Core would run while an enlisted context replays what the session already did, and it
/// refuses a transaction that anything but a save begins through EF Core (<c>EnsureCreated</c> does): the session, the
/// framework's stores and the other contexts of the scope would not be in it. What code begins on <c>context.Database</c>,
/// <see cref="SessionTransactionManager"/> refuses first, and <see cref="SessionMigrator"/> a migration. Scoped, attached to
/// every context the scope creates on the session.
/// </summary>
/// <remarks>
/// The transaction <c>SaveChanges</c> opens for its own statements outside a unit of work is not refused, and neither is
/// one that is handed to the context (<c>UseTransaction</c>), which is how the session joins it. When another
/// interceptor throws before a save begins, EF Core reports no end of the save, so the context counts as saving for the
/// rest of the scope: the guard then refuses too little, never too much.
/// </remarks>
internal sealed class SessionTransactionReplay : DbTransactionInterceptor, ISaveChangesInterceptor {
    private readonly Dictionary<DbContext, int> _saving = new(ReferenceEqualityComparer.Instance);
    private int _depth;

    public ReplayScope Suppress() {
        _depth++;
        return new ReplayScope(this);
    }

    private InterceptionResult Apply(InterceptionResult result) {
        return _depth > 0 ? InterceptionResult.Suppress() : result;
    }

    private void RefuseOutsideASave(TransactionStartingEventData eventData) {
        if (eventData.Context is not { } context || _saving.ContainsKey(context)) return;

        throw SessionTransactionManager.Refusal(context);
    }

    private void Saving(DbContext? context) {
        if (context is not null) _saving[context] = _saving.GetValueOrDefault(context) + 1;
    }

    private void Saved(DbContext? context) {
        if (context is null || !_saving.TryGetValue(context, out var saves)) return;

        if (saves > 1) _saving[context] = saves - 1;
        else _saving.Remove(context);
    }

    public override InterceptionResult<DbTransaction> TransactionStarting(
        DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result) {
        RefuseOutsideASave(eventData);
        return result;
    }

    public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
        DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
        CancellationToken cancellationToken = default) {
        RefuseOutsideASave(eventData);
        return ValueTask.FromResult(result);
    }

    public InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result) {
        Saving(eventData.Context);
        return result;
    }

    public ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) {
        Saving(eventData.Context);
        return ValueTask.FromResult(result);
    }

    public int SavedChanges(SaveChangesCompletedEventData eventData, int result) {
        Saved(eventData.Context);
        return result;
    }

    public ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default) {
        Saved(eventData.Context);
        return ValueTask.FromResult(result);
    }

    public void SaveChangesFailed(DbContextErrorEventData eventData) {
        Saved(eventData.Context);
    }

    public Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default) {
        Saved(eventData.Context);
        return Task.CompletedTask;
    }

    public void SaveChangesCanceled(DbContextEventData eventData) {
        Saved(eventData.Context);
    }

    public Task SaveChangesCanceledAsync(DbContextEventData eventData, CancellationToken cancellationToken = default) {
        Saved(eventData.Context);
        return Task.CompletedTask;
    }

    public override InterceptionResult TransactionCommitting(
        DbTransaction transaction, TransactionEventData eventData, InterceptionResult result) {
        return Apply(result);
    }

    public override ValueTask<InterceptionResult> TransactionCommittingAsync(
        DbTransaction transaction, TransactionEventData eventData, InterceptionResult result,
        CancellationToken cancellationToken = default) {
        return ValueTask.FromResult(Apply(result));
    }

    public override InterceptionResult TransactionRollingBack(
        DbTransaction transaction, TransactionEventData eventData, InterceptionResult result) {
        return Apply(result);
    }

    public override ValueTask<InterceptionResult> TransactionRollingBackAsync(
        DbTransaction transaction, TransactionEventData eventData, InterceptionResult result,
        CancellationToken cancellationToken = default) {
        return ValueTask.FromResult(Apply(result));
    }

    public override InterceptionResult CreatingSavepoint(
        DbTransaction transaction, TransactionEventData eventData, InterceptionResult result) {
        return Apply(result);
    }

    public override ValueTask<InterceptionResult> CreatingSavepointAsync(
        DbTransaction transaction, TransactionEventData eventData, InterceptionResult result,
        CancellationToken cancellationToken = default) {
        return ValueTask.FromResult(Apply(result));
    }

    public override InterceptionResult RollingBackToSavepoint(
        DbTransaction transaction, TransactionEventData eventData, InterceptionResult result) {
        return Apply(result);
    }

    public override ValueTask<InterceptionResult> RollingBackToSavepointAsync(
        DbTransaction transaction, TransactionEventData eventData, InterceptionResult result,
        CancellationToken cancellationToken = default) {
        return ValueTask.FromResult(Apply(result));
    }

    public override InterceptionResult ReleasingSavepoint(
        DbTransaction transaction, TransactionEventData eventData, InterceptionResult result) {
        return Apply(result);
    }

    public override ValueTask<InterceptionResult> ReleasingSavepointAsync(
        DbTransaction transaction, TransactionEventData eventData, InterceptionResult result,
        CancellationToken cancellationToken = default) {
        return ValueTask.FromResult(Apply(result));
    }

    internal readonly struct ReplayScope(SessionTransactionReplay owner) : IDisposable {
        public void Dispose() {
            owner._depth--;
        }
    }
}
