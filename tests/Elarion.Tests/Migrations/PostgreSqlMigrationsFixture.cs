using Elarion.Tests.Infrastructure;
using Npgsql;
using Xunit;

namespace Elarion.Tests.Migrations;

/// <summary>
/// Docker-gated PostgreSQL fixture for the migration runner integration tests: a real PostgreSQL server
/// when Docker is available; skips (never fails) when not. Each test gets its own database
/// so scenarios never see each other's schema or history.
/// </summary>
public sealed class PostgreSqlMigrationsFixture : IAsyncLifetime {
    private PostgreSqlTestDatabases? _databases;

    public bool IsAvailable { get; private set; }

    public string SkipReason { get; private set; } = "";

    /// <summary>The container's id, for running the server's own client tools in it (<c>docker exec</c>).</summary>
    public string ContainerId => _databases!.Container.Id;

    public async ValueTask InitializeAsync() {
        try {
            _databases = await PostgreSqlTestDatabases.OpenAsync();
            IsAvailable = true;
        }
        catch (Exception ex) {
            SkipReason = $"PostgreSQL Testcontainer unavailable (Docker required): {ex.Message}";
        }
    }

    public async ValueTask DisposeAsync() {
        if (_databases is not null) await _databases.DisposeAsync();
    }

    /// <summary>Creates a fresh database and returns a connection string targeting it.</summary>
    public Task<string> CreateDatabaseAsync(CancellationToken cancellationToken) {
        return _databases!.CreateAsync(cancellationToken);
    }

    /// <summary>
    /// Runs <paramref name="statement"/>, which creates or drops a database, and keeps it waiting for
    /// <paramref name="wait"/> on a lock of <paramref name="database"/>, as a busy server does with its checkpoint.
    /// </summary>
    public async Task KeepWaitingAsync(string database, TimeSpan wait, Func<Task> statement, CancellationToken cancellationToken) {
        await using var other = new NpgsqlConnection(_databases!.Container.GetConnectionString());
        await other.OpenAsync(cancellationToken);
        await using var transaction = await other.BeginTransactionAsync(cancellationToken);
        await using (var hold = new NpgsqlCommand($"COMMENT ON DATABASE \"{database}\" IS 'held'", other, transaction))
            await hold.ExecuteNonQueryAsync(cancellationToken);

        var running = statement();
        // Other classes use the same server, and a wait of theirs says nothing about this statement.
        await using (var waits = new NpgsqlCommand(
                         "SELECT EXISTS (SELECT 1 FROM pg_locks JOIN pg_database ON classid = 'pg_database'::regclass AND objid = pg_database.oid "
                         + "WHERE NOT granted AND datname = $1)", other, transaction) {
                         Parameters = { new NpgsqlParameter { Value = database } }
                     })
            while (!running.IsCompleted && await waits.ExecuteScalarAsync(cancellationToken) is not true)
                await Task.Delay(20, cancellationToken);
        await Task.WhenAny(running, Task.Delay(wait, cancellationToken));
        await transaction.RollbackAsync(cancellationToken);
        await running;
    }
}
