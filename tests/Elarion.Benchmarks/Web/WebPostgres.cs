using Npgsql;
using Testcontainers.PostgreSql;

namespace Elarion.Benchmarks.Web;

/// <summary>The PostgreSQL of a load run: the server <c>ELARION_BENCH_POSTGRES</c> names by connection string, or a container.</summary>
internal sealed class WebPostgres : IAsyncDisposable {
    private readonly PostgreSqlContainer? _container;
    private readonly string _connectionString;
    private readonly List<string> _databases = [];

    private WebPostgres(PostgreSqlContainer? container, string connectionString) {
        _container = container;
        _connectionString = connectionString;
    }

    public static async Task<WebPostgres> StartAsync() {
        if (Environment.GetEnvironmentVariable("ELARION_BENCH_POSTGRES") is { Length: > 0 } server) return new WebPostgres(null, server);

        // The commits reach the disk, as they do in production: what a commit waits for is what is measured.
        var container = new PostgreSqlBuilder("postgres:17-alpine")
            .WithCommand("-c", "fsync=on", "-c", "synchronous_commit=on", "-c", "full_page_writes=on").Build();
        await container.StartAsync();
        return new WebPostgres(container, container.GetConnectionString());
    }

    /// <summary>An empty database, dropped with this one.</summary>
    public async Task<string> CreateDatabaseAsync() {
        var name = $"elarion_web_load_{Guid.CreateVersion7():N}";
        await ExecuteAsync($"CREATE DATABASE {name}");
        _databases.Add(name);
        return new NpgsqlConnectionStringBuilder(_connectionString) { Database = name }.ConnectionString;
    }

    public async ValueTask DisposeAsync() {
        if (_container is not null) {
            await _container.DisposeAsync();
            return;
        }

        foreach (var name in _databases) await ExecuteAsync($"DROP DATABASE {name} WITH (FORCE)");
    }

    private async Task ExecuteAsync(string statement) {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(statement, connection);
        await command.ExecuteNonQueryAsync();
    }
}
