using System.Data.Common;
using Elarion.Abstractions.Pipeline;
using Elarion.Sql;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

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
/// Suppresses the physical transaction operations EF Core would run while an enlisted context replays what the SQL
/// session already did. Scoped, attached to every context the scope creates on the session; outside a replay it
/// changes nothing, so a transaction EF Core runs itself (the savepoint around <c>SaveChanges</c>) is untouched.
/// </summary>
internal sealed class SessionTransactionReplay : DbTransactionInterceptor {
    private int _depth;

    public ReplayScope Suppress() {
        _depth++;
        return new ReplayScope(this);
    }

    private InterceptionResult Apply(InterceptionResult result) {
        return _depth > 0 ? InterceptionResult.Suppress() : result;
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

/// <summary>
/// Carries the scope's unit of work in the options of a context created on the SQL session, so code that holds only
/// the context (<see cref="DbContextEachInTransactionExtensions.RunEachInTransactionAsync{TItem}"/>) begins its
/// transactions on the session. It changes no mapping and no provider service, so it contributes nothing to the
/// service-provider or model cache keys.
/// </summary>
internal sealed class SqlSessionOptionsExtension(IUnitOfWork unitOfWork) : IDbContextOptionsExtension {
    private DbContextOptionsExtensionInfo? _info;

    public IUnitOfWork UnitOfWork => unitOfWork;

    public DbContextOptionsExtensionInfo Info => _info ??= new ExtensionInfo(this);

    public void ApplyServices(IServiceCollection services) {
    }

    public void Validate(IDbContextOptions options) {
    }

    internal static IUnitOfWork? Find(DbContext db) {
        return db.GetService<IDbContextOptions>().FindExtension<SqlSessionOptionsExtension>()?.UnitOfWork;
    }

    private sealed class ExtensionInfo(SqlSessionOptionsExtension extension) : DbContextOptionsExtensionInfo(extension) {
        public override bool IsDatabaseProvider => false;

        public override string LogFragment => "on the Elarion SQL session ";

        public override int GetServiceProviderHashCode() {
            return 0;
        }

        public override bool ShouldUseSameServiceProvider(DbContextOptionsExtensionInfo other) {
            return other is ExtensionInfo;
        }

        public override void PopulateDebugInfo(IDictionary<string, string> debugInfo) {
            debugInfo["Elarion:SqlSession"] = "1";
        }
    }
}
