using Elarion.Tests.Infrastructure;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace Elarion.Tests.Migrations;

/// <summary>
/// Docker-gated PostgreSQL fixture for the migration runner integration tests: starts a real PostgreSQL
/// container when Docker is available and skips (never fails) when not. Each test gets its own database
/// so scenarios never see each other's schema or history.
/// </summary>
public sealed class PostgreSqlMigrationsFixture : IAsyncLifetime {
    private PostgreSqlContainer? _container;
    private int _databaseCounter;

    public bool IsAvailable { get; private set; }

    public string SkipReason { get; private set; } = "";

    /// <summary>The container's id, for running the server's own client tools in it (<c>docker exec</c>).</summary>
    public string ContainerId => _container!.Id;

    public async ValueTask InitializeAsync() {
        try {
            var container = await TestContainerLifecycle.Shared.StartAsync(() =>
                new PostgreSqlBuilder("postgres:17-alpine").Build());
            _container = container;
            IsAvailable = true;
        }
        catch (Exception ex) {
            SkipReason = $"PostgreSQL Testcontainer unavailable (Docker required): {ex.Message}";
        }
    }

    public async ValueTask DisposeAsync() {
        await TestContainerLifecycle.Shared.DisposeAsync(_container);
    }

    /// <summary>Creates a fresh database and returns a connection string targeting it.</summary>
    public async Task<string> CreateDatabaseAsync(CancellationToken cancellationToken) {
        var name = $"mig_test_{Interlocked.Increment(ref _databaseCounter)}";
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

    /// <summary>
    /// Runs <paramref name="statement"/>, which creates or drops a database, and keeps it waiting for
    /// <paramref name="wait"/> on a lock of <paramref name="database"/>, as a busy server does with its checkpoint.
    /// </summary>
    public async Task KeepWaitingAsync(string database, TimeSpan wait, Func<Task> statement, CancellationToken cancellationToken) {
        await using var other = new NpgsqlConnection(_container!.GetConnectionString());
        await other.OpenAsync(cancellationToken);
        await using var transaction = await other.BeginTransactionAsync(cancellationToken);
        await using (var hold = new NpgsqlCommand($"COMMENT ON DATABASE \"{database}\" IS 'held'", other, transaction))
            await hold.ExecuteNonQueryAsync(cancellationToken);

        var running = statement();
        await using (var waits = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM pg_locks WHERE NOT granted)", other, transaction))
            while (!running.IsCompleted && await waits.ExecuteScalarAsync(cancellationToken) is not true)
                await Task.Delay(20, cancellationToken);
        await Task.WhenAny(running, Task.Delay(wait, cancellationToken));
        await transaction.RollbackAsync(cancellationToken);
        await running;
    }
}
