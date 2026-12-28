using System.Data.Common;

namespace Elarion.Sql;

/// <summary>
/// The application's handle on <b>the</b> database the SQL tier talks to — the EF-free tier's counterpart to
/// EF Core's <c>DbContext</c>/<c>IDbContextFactory</c> pair. It is the single source of truth for which
/// <see cref="DbDataSource"/> the tier uses: the scoped <see cref="ISqlSession"/> opens its connection from it,
/// <see cref="SqlDatabaseExtensions.OpenSessionAsync"/> opens an owning one-shot session from it (the
/// singleton-eligible path), and a provider package's registration (<c>AddElarionPostgreSql</c>,
/// <c>AddElarionSqlite</c>) chooses its implementation.
/// </summary>
/// <remarks>
/// The seam keeps the tier from assuming a single ambient data source: a host registers a scoped implementation
/// to route per request (read the tenant from <c>ICurrentUser</c> and return that tenant's or a replica's pooled
/// data source), while the common single-database host uses the default over one <see cref="DbDataSource"/>.
/// This mirrors how the migration runner takes an explicit data source rather than resolving a global one — the
/// database is named at the seam, not assumed.
/// </remarks>
public interface ISqlDatabase {
    /// <summary>Returns the data source the current scope should open connections from.</summary>
    DbDataSource GetDataSource();

    /// <summary>
    /// Whether the current scope has a database. A database that routes per scope answers <see langword="false"/> for a
    /// scope it has none for, as a store per tenant does in no tenant and in the system scope:
    /// <see cref="GetDataSource"/> refuses there, and a unit of work begins without a transaction, so a command that works
    /// on the <see cref="ISqlCatalogSession"/> alone runs.
    /// </summary>
    /// <remarks>
    /// Only the absence of a database counts. One the scope names and may not use (a tenant that is unknown or suspended)
    /// is there, and refused by <see cref="GetDataSource"/>, also at the beginning of a unit of work.
    /// </remarks>
    bool HasDataSource => true;

    /// <summary>
    /// What tells the sessions of this database which statements of a batch are complete, so that a <see cref="SqlBatch"/>
    /// is sent in one round trip; <see langword="null"/> runs its statements one after another. The registrations of a
    /// provider's package set it; a database of your own names the provider's
    /// (<c>PostgreSqlBatchDriver.Instance</c>).
    /// </summary>
    ISqlBatchDriver? BatchDriver => null;
}

/// <summary>
/// The default <see cref="ISqlDatabase"/>: always returns the one data source it was built with
/// (a container-registered <see cref="DbDataSource"/>, or the one a provider registration such as
/// <c>AddElarionPostgreSql</c> created). The single-database happy path.
/// </summary>
internal sealed class DataSourceSqlDatabase(DbDataSource dataSource, ISqlBatchDriver? batchDriver = null)
    : ISqlDatabase {
    public ISqlBatchDriver? BatchDriver => batchDriver;

    public DbDataSource GetDataSource() {
        return dataSource;
    }
}
