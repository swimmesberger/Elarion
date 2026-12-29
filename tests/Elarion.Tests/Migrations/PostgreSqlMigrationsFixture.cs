using Elarion.Tests.Infrastructure;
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
}
