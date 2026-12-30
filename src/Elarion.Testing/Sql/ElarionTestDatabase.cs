using System.Data.Common;
using Elarion.Journals;
using Elarion.Migrations;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Testing.Sql;

/// <summary>
/// One test database (ADR-0154): a PostgreSQL database on the test server, or a SQLite file, that a
/// <see cref="TestDatabaseServer"/> created and leases to one test worker at a time. The host under test is started
/// against it, migrates it with the application's plan, and the database stays migrated across the workers that lease
/// it after.
/// </summary>
/// <remarks>
/// The host is pointed at the database through its configuration (<see cref="ConnectionString"/>, the common case),
/// or, for a host whose services are built by hand, through <see cref="Redirect"/>. Every operation that changes the
/// database first checks that the host's SQL session opens connections to this database, so that a reset can never
/// empty another one.
/// </remarks>
public abstract class ElarionTestDatabase {
    /// <summary>The database's name as messages show it: a database name, or a file path. Never a password.</summary>
    public abstract string Name { get; }

    /// <summary>The connection string the host under test connects with.</summary>
    public abstract string ConnectionString { get; }

    /// <summary>
    /// Where a host with a store per tenant on SQLite keeps its tenants' files when this database is its catalog
    /// (ADR-0166): a folder beside the file, deleted with it. <see langword="null"/> on PostgreSQL, where each tenant's
    /// store is a database <c>{Name}_{tenant}</c> on the same server, dropped with this one.
    /// </summary>
    public virtual string? TenantDirectory => null;

    /// <summary>
    /// The connection string, as the login of <see cref="ConnectionString"/>, of the tenant store at
    /// <paramref name="location"/> (a database name, as the tenant catalog records it) when this database is the catalog;
    /// <see langword="null"/> where a store is reached through the host's own registrations (SQLite, which has no roles).
    /// A reset empties a tenant's store over it, because a host that runs as a module (ADR-0248) connects to the store
    /// with the module's role, which may not empty another module's tables.
    /// </summary>
    /// <param name="location">Where the store is, as <c>TenantInfo.Location</c> names it.</param>
    protected internal virtual string? StoreConnectionString(string location) {
        return null;
    }

    /// <summary>
    /// Whether <paramref name="connection"/>, open or not, connects to this database. Decides which statements the
    /// <see cref="SqlStatementLog"/> counts, and guards <see cref="ResetAsync"/>.
    /// </summary>
    /// <param name="connection">A connection of the host's data source.</param>
    protected internal abstract bool IsConnectionTo(DbConnection connection);

    /// <summary>
    /// Points the database registrations in <paramref name="services"/>, the host's, at this database: what
    /// <c>AddElarionPostgreSql</c> or <c>AddElarionSqlite</c> registered for the SQL session, the migration plan and the
    /// database tools. For a host whose services are built by hand; a host that reads its connection string from its
    /// configuration takes <see cref="ConnectionString"/> there instead, which also reaches what the registrations do
    /// not (a cache that takes the connection string itself).
    /// </summary>
    /// <param name="services">The host's service registrations, after the provider's registration.</param>
    /// <exception cref="InvalidOperationException">No database provider is registered in <paramref name="services"/>.</exception>
    public void Redirect(IServiceCollection services) {
        ArgumentNullException.ThrowIfNull(services);

        // The provider knows how its own registrations are pointed elsewhere (the database commands use the same seam
        // for their throwaway database); its tools are read from a provider built over a copy of the registrations.
        IServiceCollection copy = new ServiceCollection();
        foreach (var descriptor in services) copy.Add(descriptor);
        var provider = copy.BuildServiceProvider();
        try {
            var tools = provider.GetService<IMigrationDatabaseTools>()
                        ?? throw new InvalidOperationException(
                            "No database provider is registered; call AddElarionPostgreSql or AddElarionSqlite before redirecting the services to a test database.");
            // A named database is taken as it is: the call completes without waiting and the result owns nothing.
            var target = tools.CreateScratchDatabaseAsync(ConnectionString, CancellationToken.None).GetAwaiter().GetResult();
            target.Redirect(services);
        }
        finally {
            provider.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    /// <summary>
    /// Applies the host's migration plan to the database, when the host registered one; a database a previous worker
    /// migrated has nothing pending.
    /// </summary>
    /// <param name="services">The host's root service provider.</param>
    /// <param name="cancellationToken">Cancels the migration.</param>
    public async Task MigrateAsync(IServiceProvider services, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(services);
        await EnsureHostUsesAsync(services, cancellationToken);
        if (services.GetService<IMigrationRunner>() is { } runner) await runner.MigrateAsync(cancellationToken);
    }

    /// <summary>
    /// Returns the database to the state the migration plan leaves: every table but the plan's histories and the
    /// tables <paramref name="options"/> keeps is emptied in one transaction, and the plan's repeatable steps, the
    /// required data among them, run again (ADR-0154). For tests whose code commits: an HTTP request, a background
    /// service, a handler outside a test scope. Data a versioned step wrote is gone afterwards; write it as required
    /// data, or keep its table.
    /// </summary>
    /// <param name="services">The host's root service provider.</param>
    /// <param name="options">The tables to keep; <see langword="null"/> keeps none.</param>
    /// <param name="cancellationToken">Cancels the reset.</param>
    /// <exception cref="InvalidOperationException">The host's SQL session connects to another database, or no provider is registered.</exception>
    public async Task ResetAsync(IServiceProvider services, TestDatabaseResetOptions? options = null,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(services);
        await EnsureHostUsesAsync(services, cancellationToken);
        var tools = services.GetService<IMigrationDatabaseTools>()
                    ?? throw new InvalidOperationException(
                        "No database provider with the database tools is registered; call AddElarionPostgreSql or AddElarionSqlite.");
        var runner = services.GetService<IMigrationRunner>();
        var histories = runner?.DescribePlan().Select(stream => stream.History).ToList() ?? [];

        // The tables are emptied over this database's own connection string, not the host's data source: a host that
        // runs as a module (spec 0089, FR-030) connects with the module's role, which may not empty another module's
        // tables. The host's tools make the provider's registrations for it, with the host's search path.
        await using var own = await tools.CreateScratchDatabaseAsync(ConnectionString, cancellationToken);
        var registrations = new ServiceCollection();
        own.Redirect(registrations);
        await using (var provider = registrations.BuildServiceProvider()) {
            await provider.GetRequiredService<IMigrationDatabaseTools>().EmptyTablesAsync(new SchemaEmptyOptions {
                KeptHistories = histories,
                KeptTables = options?.KeptTables ?? []
            }, cancellationToken);
        }

        if (runner is not null) await runner.RunRepeatableStepsAsync(cancellationToken);
        // The host remembers that the journals know its consumers, and their rows are gone.
        services.GetService<IJournalTestSupport>()?.Forget();
    }

    /// <summary>
    /// Refuses a host whose SQL session connects to another database than this one: a reset there would empty the
    /// wrong tables. Under a store per tenant the host's configured database is the tenant catalog, which is the one
    /// compared.
    /// </summary>
    /// <param name="services">The host's root service provider.</param>
    /// <param name="cancellationToken">Cancels the check.</param>
    /// <exception cref="InvalidOperationException">The host connects elsewhere, or has no SQL session.</exception>
    public async Task EnsureHostUsesAsync(IServiceProvider services, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(services);
        cancellationToken.ThrowIfCancellationRequested();
        await using var scope = services.CreateAsyncScope();
        // The catalog is the configured database on every host; a scope without a tenant reaches no tenant's store.
        var dataSource = scope.ServiceProvider.GetService<ISqlOwnStoreDatabase>()?.GetDataSource()
                         ?? scope.ServiceProvider.GetService<ISqlDatabase>()?.GetDataSource()
                         ?? throw new InvalidOperationException(
                             "The host registers no SQL database; call AddElarionPostgreSql or AddElarionSqlite.");
        await using var connection = dataSource.CreateConnection();
        if (!IsConnectionTo(connection))
            throw new InvalidOperationException(
                $"The host's SQL session connects to '{Describe(connection)}', not to the test database '{Name}'. Give the host "
                + "the test database's ConnectionString in its configuration, or call Redirect on its services.");
    }

    /// <inheritdoc />
    public override string ToString() {
        return Name;
    }

    private static string Describe(DbConnection connection) {
        return string.IsNullOrEmpty(connection.Database) || connection.Database == "main"
            ? connection.DataSource
            : connection.Database;
    }
}

/// <summary>What <see cref="ElarionTestDatabase.ResetAsync"/> leaves as it is, besides the plan's histories.</summary>
public sealed record TestDatabaseResetOptions {
    /// <summary>
    /// Tables whose rows a reset keeps, as the database names them: reference rows a versioned step wrote, until they
    /// move into required data. A <see cref="SchemaObjectName.Schema"/> of <see langword="null"/> matches the table in
    /// every schema. A kept table must not reference an emptied one.
    /// </summary>
    public IReadOnlyList<SchemaObjectName> KeptTables { get; init; } = [];
}
