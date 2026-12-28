using System.Collections.Concurrent;
using Elarion.Abstractions.Pipeline;
using Elarion.EntityFrameworkCore.UnitOfWork;
using Elarion.Migrations;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace Elarion.Tests.Infrastructure;

/// <summary>
/// The two hosts a framework store written once against the SQL session must work in, unchanged (ADR-0145): an
/// application with EF Core contexts enlisted in the session (ADR-0142), and an EF-free application on the SQL session
/// alone. The store tests run each scenario once per host.
/// </summary>
public enum StoreHost {
    /// <summary>The database registered for the SQL session, with an EF Core context enlisted in it.</summary>
    EntityFrameworkCore,

    /// <summary>The database registered for the SQL session only; no EF Core in the host.</summary>
    Sql
}

/// <summary>
/// Docker-gated PostgreSQL fixture for the store tests (ADR-0145): one container, and per <see cref="StoreHost"/> a
/// database of its own whose store tables were created by running the host's migration plan — the store's migration
/// stream (ADR-0143) — so every store test also exercises the shipped steps. Skips (never fails) when Docker is
/// unavailable. A subclass registers the store under test.
/// </summary>
public abstract class PostgreSqlStoreFixture : IAsyncLifetime {
    private readonly ConcurrentDictionary<StoreHost, Task<StoreTestHost>> _hosts = new();
    private PostgreSqlContainer? _container;
    private int _databaseCounter;

    public bool IsAvailable { get; private set; }

    public string SkipReason { get; private set; } = "";

    public async ValueTask InitializeAsync() {
        try {
            _container = await TestContainerLifecycle.Shared.StartAsync(() =>
                new PostgreSqlBuilder("postgres:17-alpine").Build());
            IsAvailable = true;
        }
        catch (Exception ex) {
            SkipReason = $"PostgreSQL Testcontainer unavailable (Docker required): {ex.Message}";
        }
    }

    public async ValueTask DisposeAsync() {
        foreach (var host in _hosts.Values) await (await host).DisposeAsync();
        await TestContainerLifecycle.Shared.DisposeAsync(_container);
    }

    /// <summary>Registers the store under test, and whatever it needs besides the database and the migration plan.</summary>
    protected abstract void AddStore(IServiceCollection services);

    /// <summary>The shared host of <paramref name="kind"/>, built and migrated on first use.</summary>
    public Task<StoreTestHost> GetHostAsync(StoreHost kind) {
        Assert.SkipUnless(IsAvailable, SkipReason);
        return _hosts.GetOrAdd(kind, CreateHostAsync);
    }

    /// <summary>
    /// A host of <paramref name="kind"/> on a fresh database whose store tables exist — created by the migration plan
    /// the host ran. <paramref name="configure"/> adds to the store's registration; the caller disposes the host.
    /// </summary>
    public async Task<StoreTestHost> CreateHostAsync(StoreHost kind, Action<IServiceCollection>? configure = null) {
        Assert.SkipUnless(IsAvailable, SkipReason);
        var connectionString = await CreateDatabaseAsync(CancellationToken.None);
        await using (var connection = new NpgsqlConnection(connectionString)) {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "CREATE TABLE store_demo_rows (id text PRIMARY KEY, tag text NOT NULL)", connection);
            await command.ExecuteNonQueryAsync();
        }

        var host = new StoreTestHost(kind, connectionString, services => {
            AddStore(services);
            configure?.Invoke(services);
        });
        await host.Services.GetRequiredService<IMigrationRunner>().MigrateAsync();
        return host;
    }

    private Task<StoreTestHost> CreateHostAsync(StoreHost kind) {
        return CreateHostAsync(kind, null);
    }

    /// <summary>
    /// Restores a <c>pg_dump</c> of the database behind <paramref name="connectionString"/> into a new, empty one with
    /// <c>pg_restore</c>, as an operator does on another server, and returns the new one's connection string.
    /// </summary>
    public async Task<string> RestoreDumpAsync(string connectionString, CancellationToken cancellationToken) {
        var restored = await CreateDatabaseAsync(cancellationToken);
        string[] dump = ["pg_dump", "-U", Login(), "-Fc", "-f", "/tmp/elarion.dump", NameOf(connectionString)];
        // Under load, Podman's API was seen to close the connection of the first command before it ran. A dump may be asked for again.
        for (var attempt = 1;; attempt++)
            try {
                await RunAsync(dump);
                break;
            }
            catch (HttpRequestException) when (attempt < 4) { }

        await RunAsync(["pg_restore", "-U", Login(), "--exit-on-error", "-d", NameOf(restored), "/tmp/elarion.dump"]);
        return restored;

        async Task RunAsync(string[] command) {
            var result = await _container!.ExecAsync(command, cancellationToken);
            if (result.ExitCode != 0) throw new InvalidOperationException($"{command[0]} failed: {result.Stderr}");
        }

        string Login() {
            return new NpgsqlConnectionStringBuilder(_container!.GetConnectionString()).Username!;
        }

        static string NameOf(string connectionString) {
            return new NpgsqlConnectionStringBuilder(connectionString).Database!;
        }
    }

    /// <summary>
    /// Another node of <paramref name="host"/>'s deployment: a host of the same kind with services of its own on the
    /// same, already migrated database, reached directly or <paramref name="through"/> a forwarder that counts its
    /// traffic. With a <paramref name="poolSize"/> it has so many connections and waits three seconds for one. The caller
    /// disposes it.
    /// </summary>
    public StoreTestHost CreatePeer(
        StoreTestHost host,
        Action<IServiceCollection>? configure = null,
        CountingForwarder? through = null,
        int? poolSize = null) {
        var connectionString = through?.ConnectionString ?? host.ConnectionString;
        if (poolSize is { } size)
            connectionString = new NpgsqlConnectionStringBuilder(connectionString) { MaxPoolSize = size, Timeout = 3 }.ConnectionString;
        return new StoreTestHost(host.Kind, connectionString, services => {
            AddStore(services);
            configure?.Invoke(services);
        });
    }

    /// <summary>Creates a fresh, empty database and returns a connection string targeting it.</summary>
    public async Task<string> CreateDatabaseAsync(CancellationToken cancellationToken) {
        Assert.SkipUnless(IsAvailable, SkipReason);
        var name = $"store_test_{Interlocked.Increment(ref _databaseCounter)}";
        await using var connection = new NpgsqlConnection(_container!.GetConnectionString());
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand($"CREATE DATABASE {name}", connection) {
            // CREATE DATABASE copies the template and waits on a checkpoint, which outlasts the default 30 s on an
            // engine busy with the rest of the suite.
            CommandTimeout = 120
        };
        await command.ExecuteNonQueryAsync(cancellationToken);
        return new NpgsqlConnectionStringBuilder(_container.GetConnectionString()) { Database = name }.ConnectionString;
    }
}

/// <summary>
/// A test host on PostgreSQL that registers its database for the SQL session, with — for
/// <see cref="StoreHost.EntityFrameworkCore"/> — <see cref="StoreHostDbContext"/> enlisted in it, as an application
/// does (ADR-0142), plus the migration plan (not applied on start; the fixture runs it). Every scope it hands out is
/// disposed with the host at the latest.
/// </summary>
public sealed class StoreTestHost : IAsyncDisposable {
    private readonly ServiceProvider _services;
    private readonly ConcurrentBag<AsyncServiceScope> _scopes = [];

    public StoreTestHost(StoreHost kind, string connectionString, Action<IServiceCollection> configure) {
        Kind = kind;
        ConnectionString = connectionString;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSql(connectionString);
        // The tests run several of these on one database. One that is about a single node takes the setting back.
        services.AddSeveralNodes();
        if (kind is StoreHost.EntityFrameworkCore)
            services.AddElarionDbContext<StoreHostDbContext>((options, connection) => options.UseNpgsql(connection));
        services.AddElarionMigrations(options => options.ApplyOnStartup = false);
        configure(services);
        _services = services.BuildServiceProvider();
    }

    public StoreHost Kind { get; }

    public string ConnectionString { get; }

    /// <summary>The root services: singletons such as a worker or a coordinator.</summary>
    public IServiceProvider Services => _services;

    /// <summary>A request scope: its SQL session, which is its unit of work, and the store on it.</summary>
    public StoreScope CreateScope() {
        var scope = _services.CreateAsyncScope();
        _scopes.Add(scope);
        return new StoreScope(Kind, scope);
    }

    /// <summary>Runs <paramref name="sql"/> on a connection of its own and returns the first column of the first row.</summary>
    public async Task<T> ScalarAsync<T>(string sql, params object[] parameters) {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var parameter in parameters) command.Parameters.Add(new NpgsqlParameter { Value = parameter });
        return (T)(await command.ExecuteScalarAsync())!;
    }

    /// <summary>The number of business rows <see cref="StoreScope.WriteBusinessRowAsync"/> wrote with <paramref name="tag"/>.</summary>
    public async Task<long> CountBusinessRowsAsync(string tag) {
        return await ScalarAsync<long>("SELECT count(*) FROM store_demo_rows WHERE tag = $1", tag);
    }

    public async ValueTask DisposeAsync() {
        foreach (var scope in _scopes) await scope.DisposeAsync();
        await _services.DisposeAsync();
    }
}

/// <summary>One request scope of a <see cref="StoreTestHost"/>.</summary>
public sealed class StoreScope(StoreHost kind, AsyncServiceScope scope) : IAsyncDisposable {
    public IServiceProvider Services => scope.ServiceProvider;

    public ISqlSession Session => Services.GetRequiredService<ISqlSession>();

    public IUnitOfWork UnitOfWork => Services.GetRequiredService<IUnitOfWork>();

    public T Get<T>() where T : notnull {
        return Services.GetRequiredService<T>();
    }

    /// <summary>
    /// Writes a business row the way the host's handlers do: through the EF Core context enlisted in the session, or
    /// through the session itself. Either way it joins the unit of work's transaction when one is open.
    /// </summary>
    public async Task WriteBusinessRowAsync(string tag, CancellationToken ct) {
        var id = Guid.NewGuid().ToString("N");
        if (kind is StoreHost.EntityFrameworkCore) {
            var context = Services.GetRequiredService<StoreHostDbContext>();
            context.DemoRows.Add(new StoreDemoRow { Id = id, Tag = tag });
            await context.SaveChangesAsync(ct);
            return;
        }

        await Session.ExecuteAsync($"INSERT INTO store_demo_rows (id, tag) VALUES ({id}, {tag})", ct);
    }

    /// <summary>The value of the <c>lock_timeout</c> setting on the session's connection, in its transaction.</summary>
    public async Task<string> CurrentLockTimeoutAsync(CancellationToken ct) {
        return (await Session.QueryValueAsync<string>($"SELECT current_setting('lock_timeout')", ct))!;
    }

    public ValueTask DisposeAsync() {
        return scope.DisposeAsync();
    }
}

/// <summary>The EF Core context of a <see cref="StoreHost.EntityFrameworkCore"/> host: business rows only.</summary>
public sealed class StoreHostDbContext(DbContextOptions<StoreHostDbContext> options) : DbContext(options) {
    public DbSet<StoreDemoRow> DemoRows => Set<StoreDemoRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) {
        modelBuilder.Entity<StoreDemoRow>(builder => {
            builder.ToTable("store_demo_rows");
            builder.HasKey(row => row.Id);
            builder.Property(row => row.Id).HasColumnName("id");
            builder.Property(row => row.Tag).HasColumnName("tag");
        });
    }
}

/// <summary>A business row a test writes in the unit of work beside a store's row.</summary>
public sealed class StoreDemoRow {
    public required string Id { get; init; }

    public required string Tag { get; init; }
}
