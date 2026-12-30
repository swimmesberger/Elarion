using System.Collections.Concurrent;
using Elarion.EntityFrameworkCore.UnitOfWork;
using Elarion.Migrations;
using Elarion.Sql.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Infrastructure;

/// <summary>
/// A store host as the provider-neutral store suites see it (ADR-0145): the services, a request scope, and the count
/// of the business rows a scope wrote. One view over a <see cref="StoreTestHost"/> (PostgreSQL) or a
/// <see cref="SqliteStoreTestHost"/>, so a suite for a store that keeps its table on both databases runs unchanged.
/// </summary>
public sealed class StoreHostView(
    StoreHost kind,
    IServiceProvider services,
    Func<StoreTestScope> createScope,
    Func<string, Task<long>> countBusinessRows) {
    public StoreHost Kind { get; } = kind;

    /// <summary>The root services: singletons such as a worker or a coordinator.</summary>
    public IServiceProvider Services { get; } = services;

    /// <summary>A request scope: its SQL session, which is its unit of work, and the store on it.</summary>
    public StoreTestScope CreateScope() {
        return createScope();
    }

    /// <summary>The number of business rows <see cref="StoreTestScope.WriteBusinessRowAsync"/> wrote with <paramref name="tag"/>.</summary>
    public Task<long> CountBusinessRowsAsync(string tag) {
        return countBusinessRows(tag);
    }

    public static StoreHostView Of(StoreTestHost host) {
        return new StoreHostView(host.Kind, host.Services, host.CreateScope, host.CountBusinessRowsAsync);
    }

    public static StoreHostView Of(SqliteStoreTestHost host) {
        return new StoreHostView(host.Kind, host.Services, host.CreateScope, host.CountBusinessRowsAsync);
    }
}

/// <summary>
/// The SQLite counterpart of <see cref="PostgreSqlStoreFixture"/>, for the stores that keep their tables on SQLite as
/// well (ADR-0145: settings and web push): per <see cref="StoreHost"/> a database file of its own whose store tables
/// were created by running the host's migration plan. SQLite runs in process, so it never skips. A subclass registers
/// the store under test.
/// </summary>
public abstract class SqliteStoreFixture : IDisposable {
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), "elarion_sqlite_store_" + Guid.CreateVersion7().ToString("N"));

    private readonly ConcurrentDictionary<StoreHost, Lazy<Task<SqliteStoreTestHost>>> _hosts = new();
    private int _databaseCounter;

    protected SqliteStoreFixture() {
        Directory.CreateDirectory(_directory);
    }

    /// <summary>Registers the store under test, and whatever it needs besides the database and the migration plan.</summary>
    protected abstract void AddStore(IServiceCollection services);

    /// <summary>The shared host of <paramref name="kind"/>, built and migrated on first use.</summary>
    public Task<SqliteStoreTestHost> GetHostAsync(StoreHost kind) {
        return _hosts.GetOrAdd(kind, k => new Lazy<Task<SqliteStoreTestHost>>(() => CreateHostAsync(k))).Value;
    }

    /// <summary>
    /// A host of <paramref name="kind"/> on a fresh database whose store tables exist — created by the migration plan
    /// the host ran. <paramref name="configure"/> adds to the store's registration; the caller disposes the host.
    /// </summary>
    public async Task<SqliteStoreTestHost> CreateHostAsync(StoreHost kind, Action<IServiceCollection>? configure = null) {
        var connectionString = CreateConnectionString();
        await using (var connection = new SqliteConnection(connectionString)) {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE store_demo_rows (id TEXT PRIMARY KEY, tag TEXT NOT NULL)";
            await command.ExecuteNonQueryAsync();
        }

        var host = new SqliteStoreTestHost(kind, connectionString, services => {
            AddStore(services);
            configure?.Invoke(services);
        });
        await host.Services.GetRequiredService<IMigrationRunner>().MigrateAsync();
        return host;
    }

    /// <summary>
    /// Another node of <paramref name="host"/>'s deployment: a host of the same kind with services of its own on the
    /// same, already migrated database. The caller disposes it.
    /// </summary>
    public SqliteStoreTestHost CreatePeer(SqliteStoreTestHost host, Action<IServiceCollection>? configure = null) {
        return new SqliteStoreTestHost(host.Kind, host.ConnectionString, services => {
            AddStore(services);
            configure?.Invoke(services);
        });
    }

    /// <summary>A connection string for a fresh, empty database file.</summary>
    public string CreateConnectionString() {
        var path = Path.Combine(_directory, $"store_{Interlocked.Increment(ref _databaseCounter)}.db");
        return new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ConnectionString;
    }

    public void Dispose() {
        foreach (var host in _hosts.Values)
            if (host.IsValueCreated && host.Value.IsCompletedSuccessfully)
                host.Value.Result.DisposeAsync().AsTask().GetAwaiter().GetResult();

        try {
            Directory.Delete(_directory, true);
        }
        catch (IOException) {
            // Best-effort temp cleanup; the OS reclaims it regardless.
        }

        GC.SuppressFinalize(this);
    }
}

/// <summary>
/// A test host on SQLite that registers its database for the SQL session, with — for
/// <see cref="StoreHost.EntityFrameworkCore"/> — <see cref="StoreHostDbContext"/> enlisted in it, plus the migration
/// plan (not applied on start; the fixture runs it).
/// </summary>
public sealed class SqliteStoreTestHost : IAsyncDisposable {
    private readonly ServiceProvider _services;
    private readonly ConcurrentBag<AsyncServiceScope> _scopes = [];

    public SqliteStoreTestHost(StoreHost kind, string connectionString, Action<IServiceCollection> configure) {
        Kind = kind;
        ConnectionString = connectionString;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionSqlite(connectionString);
        if (kind is StoreHost.EntityFrameworkCore)
            services.AddElarionDbContext<StoreHostDbContext>((options, connection) => options.UseSqlite(connection));
        services.AddElarionMigrations(options => options.ApplyOnStartup = false);
        configure(services);
        _services = services.BuildServiceProvider();
    }

    public StoreHost Kind { get; }

    public string ConnectionString { get; }

    /// <summary>The root services.</summary>
    public IServiceProvider Services => _services;

    /// <summary>A request scope: its SQL session, which is its unit of work, and the store on it.</summary>
    public StoreTestScope CreateScope() {
        var scope = _services.CreateAsyncScope();
        _scopes.Add(scope);
        return new StoreTestScope(Kind, scope);
    }

    /// <summary>Runs <paramref name="sql"/> on a connection of its own and returns the first column of the first row.</summary>
    public async Task<object?> ScalarAsync(string sql) {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync();
    }

    /// <summary>The number of business rows <see cref="StoreTestScope.WriteBusinessRowAsync"/> wrote with <paramref name="tag"/>.</summary>
    public async Task<long> CountBusinessRowsAsync(string tag) {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM store_demo_rows WHERE tag = $tag";
        command.Parameters.AddWithValue("$tag", tag);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    public async ValueTask DisposeAsync() {
        foreach (var scope in _scopes) await scope.DisposeAsync();
        await _services.DisposeAsync();
    }
}
