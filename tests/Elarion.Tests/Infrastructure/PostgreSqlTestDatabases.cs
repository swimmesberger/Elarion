using System.Collections.Concurrent;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

[assembly: AssemblyFixture(typeof(Elarion.Tests.Infrastructure.SharedPostgreSqlServer))]

namespace Elarion.Tests.Infrastructure;

/// <summary>
/// The databases of one fixture, on the PostgreSQL server the fixtures of a run share. Everything PostgreSQL keeps per
/// database (tables, extensions, advisory locks, notifications) is the fixture's own. What it keeps per server is not:
/// a role needs a name of its own, and a look at <c>pg_stat_activity</c>, <c>pg_locks</c> or <c>pg_database</c> asks for
/// <c>current_database()</c>. A test that stops or configures its server starts one through
/// <see cref="TestContainerLifecycle"/>.
/// </summary>
internal sealed class PostgreSqlTestDatabases : IAsyncDisposable {
    private static int _count;
    private readonly ConcurrentQueue<string> _names = new();
    private readonly string _server;

    private PostgreSqlTestDatabases(PostgreSqlContainer container) {
        Container = container;
        // Not pooled: a pool would keep connections to the maintenance database for the whole run.
        _server = new NpgsqlConnectionStringBuilder(container.GetConnectionString()) { Pooling = false }.ConnectionString;
    }

    /// <summary>The server's container, for its client tools.</summary>
    public PostgreSqlContainer Container { get; }

    /// <summary>Starts the shared server with the first fixture that asks. Throws when there is no container engine.</summary>
    public static async Task<PostgreSqlTestDatabases> OpenAsync() {
        return new PostgreSqlTestDatabases(await SharedPostgreSqlServer.GetAsync());
    }

    /// <summary>Creates an empty database and returns its connection string.</summary>
    public async Task<string> CreateAsync(CancellationToken cancellationToken = default) {
        var name = $"elarion_tests_{Interlocked.Increment(ref _count)}";
        _names.Enqueue(name);
        await using var connection = new NpgsqlConnection(_server);
        await connection.OpenAsync(cancellationToken);
        await ExecuteAsync(connection, $"CREATE DATABASE {name}", cancellationToken);
        return new NpgsqlConnectionStringBuilder(Container.GetConnectionString()) { Database = name }.ConnectionString;
    }

    /// <summary>
    /// Drops the fixture's databases, since a run creates more of them than a disk of a build machine holds. Never throws:
    /// the tests have passed by now, and what is left goes with the server.
    /// </summary>
    public async ValueTask DisposeAsync() {
        try {
            await using var connection = new NpgsqlConnection(_server);
            await connection.OpenAsync();
            foreach (var name in _names)
                foreach (var database in await WithTenantsAsync(connection, name))
                    await ExecuteAsync(connection, $"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE)", CancellationToken.None);
        }
        catch (Exception ex) {
            TestContext.Current.SendDiagnosticMessage($"Test databases were not dropped: {ex.Message}");
        }
    }

    // The databases of a host with a store per tenant are named after their catalog (ADR-0166).
    private static async Task<List<string>> WithTenantsAsync(NpgsqlConnection connection, string name) {
        await using var command = new NpgsqlCommand(
            "SELECT datname FROM pg_database WHERE datname = $1 OR starts_with(datname, $1 || '_')", connection) {
            Parameters = { new NpgsqlParameter { Value = name } }
        };
        await using var reader = await command.ExecuteReaderAsync();
        var names = new List<string>();
        while (await reader.ReadAsync()) names.Add(reader.GetString(0));
        return names;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, CancellationToken cancellationToken) {
        await using var command = new NpgsqlCommand(sql, connection) {
            // CREATE DATABASE copies the template and DROP DATABASE waits for a checkpoint and for every session of the
            // server, which outlasts the default 30 s on an engine busy with the rest of the suite.
            CommandTimeout = 120
        };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

/// <summary>The server behind <see cref="PostgreSqlTestDatabases"/>; as an assembly fixture it is stopped after the run.</summary>
public sealed class SharedPostgreSqlServer : IAsyncDisposable {
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static PostgreSqlContainer? _container;

    internal static async Task<PostgreSqlContainer> GetAsync() {
        await Gate.WaitAsync(TestContext.Current.CancellationToken);
        try {
            // A start that failed is not kept: the next fixture tries again instead of skipping with it.
            return _container ??= await TestContainerLifecycle.Shared.StartAsync(static () =>
                new PostgreSqlBuilder("postgres:17-alpine")
                    // Every class that runs has several pools, and a pool keeps its connections for minutes.
                    .WithCommand("-c", "max_connections=1000")
                    // The 64 MB a container has by default are too few for the statistics and the parallel queries of all.
                    .WithCreateParameterModifier(static parameters => parameters.HostConfig!.ShmSize = 256L * 1024 * 1024)
                    .Build());
        }
        finally {
            Gate.Release();
        }
    }

    public ValueTask DisposeAsync() {
        return TestContainerLifecycle.Shared.DisposeAsync(_container);
    }
}
