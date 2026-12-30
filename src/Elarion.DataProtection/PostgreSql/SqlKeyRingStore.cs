using System.Data.Common;
using Elarion.DataProtection.PostgreSql.Migrations;
using Elarion.Sql;
using Elarion.Sql.Stores;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.DataProtection.PostgreSql;

/// <summary>
/// The table of the key ring, on sessions of its own in the catalog (ADR-0261, decision 2): never part of a caller's unit
/// of work, because a key that a rollback took back would already have encrypted something.
/// </summary>
internal sealed class SqlKeyRingStore(IServiceScopeFactory scopes) {
    /// <summary>Every copy of every entry.</summary>
    /// <exception cref="KeyRingException">The table is not there.</exception>
    public Task<List<KeyRingRow>> ReadAsync(CancellationToken cancellationToken) {
        return OnTableAsync(async database => {
            await using var session = await database.OpenSessionAsync(cancellationToken).ConfigureAwait(false);
            return await session.RunAsync(KeyRingStatements.All(), cancellationToken).ConfigureAwait(false);
        });
    }

    /// <summary>How many copies the table holds.</summary>
    /// <exception cref="KeyRingException">The table is not there.</exception>
    public Task<long> CountAsync(CancellationToken cancellationToken) {
        return OnTableAsync(async database => {
            await using var session = await database.OpenSessionAsync(cancellationToken).ConfigureAwait(false);
            return await session.RunAsync(KeyRingStatements.Count(), cancellationToken).ConfigureAwait(false);
        });
    }

    /// <summary>
    /// Runs <paramref name="write"/> with the rows as they are while no other node writes, in one transaction that commits
    /// when it returns and leaves the key ring as it was when it throws.
    /// </summary>
    /// <exception cref="KeyRingException">The table is not there, or <paramref name="write"/> refused.</exception>
    public Task<T> WriteAsync<T>(Func<List<KeyRingRow>, ISqlTransaction, Task<T>> write, CancellationToken cancellationToken) {
        return OnTableAsync(async database => {
            await using var transaction = await database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await transaction.RunAsync(KeyRingStatements.Lock(KeyRingStatements.LockText), cancellationToken).ConfigureAwait(false);
            var rows = await transaction.RunAsync(KeyRingStatements.All(), cancellationToken).ConfigureAwait(false);
            var result = await write(rows, transaction).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return result;
        });
    }

    private async Task<T> OnTableAsync<T>(Func<ISqlOwnStoreDatabase, Task<T>> work) {
        await using var scope = scopes.CreateAsyncScope();
        try {
            return await work(scope.ServiceProvider.GetRequiredService<ISqlOwnStoreDatabase>()).ConfigureAwait(false);
        }
        catch (DbException ex) when (StoreDatabase.IsMissingTableOrColumn(ex)) {
            throw new KeyRingException(KeyRingFailure.TableMissing,
                $"The key ring's table is not there: migration step {KeyRingMigrations.Stream.Name} 1 ('Create the key ring table') "
                + "did not run on this database. Let the host apply its migrations at start (AddElarionMigrations), or run the "
                + "application's command 'db migrate' before it starts.", ex);
        }
    }
}
