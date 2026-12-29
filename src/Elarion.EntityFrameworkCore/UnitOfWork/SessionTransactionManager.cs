using System.Data.Common;
using System.Transactions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using IsolationLevel = System.Data.IsolationLevel;

namespace Elarion.EntityFrameworkCore.UnitOfWork;

/// <summary>
/// What <c>context.Database</c> begins, joins and ends transactions with, on a context on the SQL session: EF Core's own
/// connection for everything but a begin, which it refuses (ADR-0303).
/// </summary>
/// <remarks>
/// <see cref="SessionTransactionReplay"/> refuses a begin as well, on every way through EF Core, but only where there is no
/// transaction yet: inside a unit of work EF Core stops first, with a message that knows nothing of the session. That is
/// where most code runs, so the answer has to come from here. <c>SaveChanges</c> does not pass through this type; it begins
/// on the connection itself.
/// </remarks>
internal sealed class SessionTransactionManager(IRelationalConnection connection, ICurrentDbContext current)
    : IRelationalTransactionManager, ITransactionEnlistmentManager {
    public IDbContextTransaction? CurrentTransaction => connection.CurrentTransaction;

    public Transaction? EnlistedTransaction => (connection as ITransactionEnlistmentManager)?.EnlistedTransaction;

    /// <summary>The exception for a transaction begun on a context that is on the session.</summary>
    internal static InvalidOperationException Refusal(DbContext context) {
        return new InvalidOperationException(
            $"{context.GetType().Name} is on the SQL session, which owns the transaction: one begun on the context would "
            + "not hold what the session, the framework's stores and the other contexts write. Begin a unit of work with "
            + "IUnitOfWork.BeginAsync, which the context joins; a command's handler is in one already. For the schema "
            + "(EnsureCreated, Migrate), use the migration plan (AddElarionMigrations) or a context that is not on the "
            + "session.");
    }

    public IDbContextTransaction BeginTransaction() {
        throw Refusal(current.Context);
    }

    public IDbContextTransaction BeginTransaction(IsolationLevel isolationLevel) {
        throw Refusal(current.Context);
    }

    public Task<IDbContextTransaction> BeginTransactionAsync(CancellationToken cancellationToken = default) {
        throw Refusal(current.Context);
    }

    public Task<IDbContextTransaction> BeginTransactionAsync(
        IsolationLevel isolationLevel, CancellationToken cancellationToken = default) {
        throw Refusal(current.Context);
    }

    public IDbContextTransaction? UseTransaction(DbTransaction? transaction) {
        return connection.UseTransaction(transaction);
    }

    public IDbContextTransaction? UseTransaction(DbTransaction? transaction, Guid transactionId) {
        return connection.UseTransaction(transaction, transactionId);
    }

    public Task<IDbContextTransaction?> UseTransactionAsync(
        DbTransaction? transaction, CancellationToken cancellationToken = default) {
        return connection.UseTransactionAsync(transaction, cancellationToken);
    }

    public Task<IDbContextTransaction?> UseTransactionAsync(
        DbTransaction? transaction, Guid transactionId, CancellationToken cancellationToken = default) {
        return connection.UseTransactionAsync(transaction, transactionId, cancellationToken);
    }

    public void CommitTransaction() {
        connection.CommitTransaction();
    }

    public Task CommitTransactionAsync(CancellationToken cancellationToken = default) {
        return connection.CommitTransactionAsync(cancellationToken);
    }

    public void RollbackTransaction() {
        connection.RollbackTransaction();
    }

    public Task RollbackTransactionAsync(CancellationToken cancellationToken = default) {
        return connection.RollbackTransactionAsync(cancellationToken);
    }

    public void EnlistTransaction(Transaction? transaction) {
        if (connection is not ITransactionEnlistmentManager enlistment)
            throw new InvalidOperationException("The EF Core provider does not support enlisting in an ambient transaction.");

        enlistment.EnlistTransaction(transaction);
    }

    public void ResetState() {
        connection.ResetState();
    }

    public Task ResetStateAsync(CancellationToken cancellationToken = default) {
        return connection.ResetStateAsync(cancellationToken);
    }
}
