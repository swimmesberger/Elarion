using System.Data.Common;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Sql;

/// <summary>
/// The handle on the <b>catalog</b>, the store that belongs to no tenant (ADR-0160): the catalog's counterpart to
/// <see cref="ISqlDatabase"/>, and a type of its own, so a store that lives in the catalog says so by the handle it
/// resolves and is never handed a tenant's database. A singleton-eligible store opens a one-shot session or a
/// transaction from it (<see cref="SqlOwnStoreDatabaseExtensions"/>); scoped code injects <see cref="ISqlOwnStoreSession"/>.
/// </summary>
/// <remarks>
/// On a host with one database it hands out that database's data source; on a store per tenant, the catalog's own
/// (<see cref="SqlServiceCollectionExtensions.AddElarionSqlOwnStoreDatabase"/>).
/// </remarks>
public interface ISqlOwnStoreDatabase {
    /// <summary>Returns the data source of the catalog.</summary>
    DbDataSource GetDataSource();

    /// <summary>As <see cref="ISqlDatabase.BatchDriver"/>, for the sessions on the catalog.</summary>
    ISqlBatchDriver? BatchDriver => null;
}

/// <summary>The catalog over one data source: the database of a single-database host, or the catalog's own.</summary>
internal sealed class DataSourceOwnStoreDatabase(DbDataSource dataSource, ISqlBatchDriver? batchDriver = null)
    : ISqlOwnStoreDatabase {
    public ISqlBatchDriver? BatchDriver => batchDriver;

    public DbDataSource GetDataSource() {
        return dataSource;
    }
}

/// <summary>
/// The catalog of a host that routes its one <see cref="ISqlDatabase"/> per scope itself
/// (<c>AddElarionSqlDatabase&lt;TDatabase&gt;</c>): the database the scope routes to, as before the catalog existed.
/// </summary>
internal sealed class RoutedOwnStoreDatabase(ISqlDatabase database) : ISqlOwnStoreDatabase {
    public ISqlBatchDriver? BatchDriver => database.BatchDriver;

    public DbDataSource GetDataSource() {
        return database.GetDataSource();
    }
}

/// <summary>
/// One-shot sessions and transactions on the <see cref="ISqlOwnStoreDatabase"/>, as
/// <see cref="SqlDatabaseExtensions"/> opens them on the <see cref="ISqlDatabase"/>: outside any unit of work, each owning
/// a pooled connection of the catalog until it is disposed.
/// </summary>
public static class SqlOwnStoreDatabaseExtensions {
    /// <summary>
    /// Opens an owning one-shot session on the catalog, as <see cref="SqlDatabaseExtensions.OpenSessionAsync"/> does on
    /// the database.
    /// </summary>
    /// <param name="catalog">The catalog.</param>
    /// <param name="cancellationToken">Cancels opening the connection.</param>
    public static async ValueTask<ISqlOwnedSession> OpenSessionAsync(
        this ISqlOwnStoreDatabase catalog, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(catalog);
        var connection = await catalog.GetDataSource().OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return new OwnedSqlSession(connection, catalog.BatchDriver);
    }

    /// <summary>
    /// Opens an owning, transactional one-shot session on the catalog, as
    /// <see cref="SqlDatabaseExtensions.BeginTransactionAsync(ISqlDatabase, System.Data.IsolationLevel?, CancellationToken)"/>
    /// does on the database: commit it explicitly; disposing it without a commit rolls back.
    /// </summary>
    /// <param name="catalog">The catalog.</param>
    /// <param name="isolationLevel">Optional isolation level for the transaction; omit for the provider's default.</param>
    /// <param name="cancellationToken">Cancels opening the connection and beginning the transaction.</param>
    public static ValueTask<ISqlTransaction> BeginTransactionAsync(
        this ISqlOwnStoreDatabase catalog, System.Data.IsolationLevel? isolationLevel = null,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(catalog);
        return SqlDatabaseExtensions.BeginTransactionAsync(
            catalog.GetDataSource(), catalog.BatchDriver, isolationLevel, cancellationToken);
    }

    /// <summary>Opens an owning, transactional one-shot session on the catalog at the provider's default level.</summary>
    /// <param name="catalog">The catalog.</param>
    /// <param name="cancellationToken">Cancels opening the connection and beginning the transaction.</param>
    public static ValueTask<ISqlTransaction> BeginTransactionAsync(
        this ISqlOwnStoreDatabase catalog, CancellationToken cancellationToken) {
        return catalog.BeginTransactionAsync(isolationLevel: null, cancellationToken);
    }
}
