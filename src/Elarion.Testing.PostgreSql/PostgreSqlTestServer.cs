using System.Data.Common;
using Elarion.Sql.PostgreSql;
using Elarion.Testing.Sql;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Elarion.Testing.PostgreSql;

/// <summary>
/// The PostgreSQL server of a test run (ADR-0154): one container started through Testcontainers on first use, or a
/// server the run names (<see cref="PostgreSqlTestServerOptions.ConnectionString"/>), and on it a database of its own
/// for every parallel test worker, leased from the pool of <see cref="TestDatabaseServer"/>. Each database is created
/// empty and migrated by the first host started against it; the next fixture of the same pool gets it back migrated.
/// </summary>
/// <remarks>
/// <para>
/// When the container cannot start — no container runtime runs — every lease throws
/// <see cref="TestDatabaseUnavailableException"/>, which the fixture turns into
/// <see cref="ElarionTestFixture.UnavailableReason"/>, so that a test skips instead of failing. The start is attempted
/// once per server, with retries for a runtime that refuses a burst of requests.
/// </para>
/// <para>
/// The databases are created and dropped over an <see cref="UnpooledNpgsqlSession"/>, which leaves nothing in
/// Npgsql's process-wide pool registry. Disposing the server drops the databases it created on a named server, and
/// stops its container.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// public sealed class OrdersHost() : ElarionTestFixture(PostgreSqlTestServer.Default), IAsyncLifetime { … }
///
/// // An image with an extension the application's plan enables, shared by the run's fixtures:
/// public static class Servers {
///     public static readonly PostgreSqlTestServer Timescale = new(new() { Image = "timescale/timescaledb:latest-pg17" });
/// }
/// </code>
/// </example>
public sealed class PostgreSqlTestServer : TestDatabaseServer {
    private static readonly Lazy<PostgreSqlTestServer> DefaultServer = new(() => new PostgreSqlTestServer());

    private readonly PostgreSqlTestServerOptions _options;
    private readonly Lazy<Task<string>> _server;
    private readonly string _run = Guid.CreateVersion7().ToString("N")[^8..];
    private PostgreSqlContainer? _container;
    private int _count;

    /// <summary>Creates a server; nothing starts until the first lease.</summary>
    /// <param name="options">The image or the server to use; <see langword="null"/> takes the defaults.</param>
    public PostgreSqlTestServer(PostgreSqlTestServerOptions? options = null) {
        _options = options ?? new PostgreSqlTestServerOptions();
        ArgumentException.ThrowIfNullOrWhiteSpace(_options.Image);
        ArgumentOutOfRangeException.ThrowIfLessThan(_options.StartAttempts, 1);
        _server = new Lazy<Task<string>>(StartAsync);
        // Testcontainers' reaper removes the container after the run as well; this stops it when the process ends
        // normally, and drops the databases on a named server, where no reaper looks.
        AppDomain.CurrentDomain.ProcessExit += (_, _) => DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    /// <summary>The server of the test process: a container of <c>postgres:17-alpine</c>, stopped when the process exits.</summary>
    public static PostgreSqlTestServer Default => DefaultServer.Value;

    /// <inheritdoc />
    protected override async Task<ElarionTestDatabase> CreateDatabaseAsync(CancellationToken cancellationToken) {
        var server = await _server.Value.WaitAsync(cancellationToken);
        var name = $"elarion_test_{_run}_{Interlocked.Increment(ref _count)}";
        await ExecuteAsync(server, $"CREATE DATABASE \"{name}\"", cancellationToken);
        return new PostgreSqlTestDatabase(name,
            new NpgsqlConnectionStringBuilder(server) { Database = name }.ConnectionString);
    }

    /// <inheritdoc />
    protected override async ValueTask DropDatabaseAsync(ElarionTestDatabase database) {
        // A container's databases go with the container.
        if (_container is not null || !_server.IsValueCreated || !_server.Value.IsCompletedSuccessfully) return;

        var server = _server.Value.Result;
        await ExecuteAsync(server, $"DROP DATABASE IF EXISTS \"{database.Name}\" WITH (FORCE)", CancellationToken.None);
        // The tenants' databases of a host with a store per tenant go with their catalog (ADR-0166).
        foreach (var tenant in await TenantDatabasesAsync(server, database.Name))
            await ExecuteAsync(server, $"DROP DATABASE IF EXISTS \"{tenant}\" WITH (FORCE)", CancellationToken.None);
    }

    private static async Task<List<string>> TenantDatabasesAsync(string connectionString, string catalog) {
        await using var session = await UnpooledNpgsqlSession.OpenAsync(connectionString, CancellationToken.None);
        await using var command = new NpgsqlCommand(
            "SELECT datname FROM pg_database WHERE starts_with(datname, @prefix)", session.Connection);
        command.Parameters.AddWithValue("prefix", catalog + "_");
        await using var reader = await command.ExecuteReaderAsync(CancellationToken.None);
        var names = new List<string>();
        while (await reader.ReadAsync(CancellationToken.None)) names.Add(reader.GetString(0));
        return names;
    }

    /// <inheritdoc />
    public override async ValueTask DisposeAsync() {
        await base.DisposeAsync();
        var container = Interlocked.Exchange(ref _container, null);
        if (container is not null) await container.DisposeAsync();
    }

    private async Task<string> StartAsync() {
        if (_options.ConnectionString is { } named) {
            try {
                await ExecuteAsync(named, "SELECT 1", CancellationToken.None);
                return named;
            }
            catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException) {
                throw new TestDatabaseUnavailableException($"The PostgreSQL test server is unavailable: {ex.Message}", ex);
            }
        }

        Exception? failure = null;
        for (var attempt = 1; attempt <= _options.StartAttempts; attempt++) {
            PostgreSqlContainer? container = null;
            try {
                container = new PostgreSqlBuilder(_options.Image).Build();
                await container.StartAsync();
                _container = container;
                return container.GetConnectionString();
            }
            catch (Exception ex) {
                failure = ex;
                if (container is not null) await DisposeQuietlyAsync(container);
                // Building fails at once without a container runtime: nothing to retry.
                if (container is null) break;

                await Task.Delay(TimeSpan.FromSeconds(2 * attempt));
            }
        }

        throw new TestDatabaseUnavailableException(
            $"The PostgreSQL test container ({_options.Image}) could not start; a container runtime is required: {failure?.Message}",
            failure);
    }

    private static async Task ExecuteAsync(string connectionString, string sql, CancellationToken cancellationToken) {
        await using var session = await UnpooledNpgsqlSession.OpenAsync(connectionString, cancellationToken);
        await using var command = new NpgsqlCommand(sql, session.Connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task DisposeQuietlyAsync(IAsyncDisposable container) {
        try {
            await container.DisposeAsync();
        }
        catch (Exception) {
            // A container that failed to start may fail to stop too; the start failure is the one reported.
        }
    }

    private sealed class PostgreSqlTestDatabase(string name, string connectionString) : ElarionTestDatabase {
        public override string Name => name;

        public override string ConnectionString => connectionString;

        // A tenant's store is a database on the same server, reached by this database's login.
        protected override string StoreConnectionString(string location) {
            return new NpgsqlConnectionStringBuilder(connectionString) { Database = location }.ConnectionString;
        }

        // A tenant's database of a store per tenant, {name}_{tenant}, is this database's too.
        protected override bool IsConnectionTo(DbConnection connection) {
            return connection is NpgsqlConnection
                   && (string.Equals(connection.Database, name, StringComparison.Ordinal)
                       || connection.Database.StartsWith(name + "_", StringComparison.Ordinal));
        }
    }
}

/// <summary>Where <see cref="PostgreSqlTestServer"/> takes its server from.</summary>
public sealed record PostgreSqlTestServerOptions {
    /// <summary>
    /// The container image, when no <see cref="ConnectionString"/> is given: <c>postgres:17-alpine</c> by default; an
    /// image with the extensions the plan enables otherwise (<c>timescale/timescaledb:latest-pg17</c>).
    /// </summary>
    public string Image { get; init; } = "postgres:17-alpine";

    /// <summary>
    /// A running server to create the databases on instead of a container: a user that may create databases, connected
    /// to a maintenance database. Read it from the environment so that a pipeline with a service container sets it.
    /// </summary>
    public string? ConnectionString { get; init; }

    /// <summary>How often a container start is tried before the server is unavailable; 3 by default.</summary>
    public int StartAttempts { get; init; } = 3;
}
