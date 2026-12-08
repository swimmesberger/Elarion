using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>Docker-gated PostgreSQL fixture for spec 0040: creates the tables of the write records once.</summary>
public sealed class PostgreSqlWritesFixture : IAsyncLifetime {
    private PostgreSqlContainer? _container;
    private NpgsqlDataSource? _dataSource;

    public bool IsAvailable { get; private set; }

    public string SkipReason { get; private set; } = "";

    public NpgsqlDataSource DataSource => _dataSource ?? throw new InvalidOperationException("Fixture unavailable.");

    public async ValueTask InitializeAsync() {
        try {
            var container = await TestContainerLifecycle.Shared.StartAsync(() =>
                new PostgreSqlBuilder("postgres:17-alpine").Build());
            _container = container;
            _dataSource = NpgsqlDataSource.Create(container.GetConnectionString());
            await using var command = _dataSource.CreateCommand(SqlWritesTests.Schema);
            await command.ExecuteNonQueryAsync();
            IsAvailable = true;
        }
        catch (Exception ex) {
            SkipReason = $"PostgreSQL Testcontainer unavailable (Docker required): {ex.Message}";
        }
    }

    public async ValueTask DisposeAsync() {
        if (_dataSource is not null) await _dataSource.DisposeAsync();
        await TestContainerLifecycle.Shared.DisposeAsync(_container);
    }
}

/// <summary>Spec 0040 on PostgreSQL: the shared scenarios.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlWritesTests(PostgreSqlWritesFixture fixture)
    : SqlWritesTests, IClassFixture<PostgreSqlWritesFixture> {
    protected override bool IsAvailable => fixture.IsAvailable;

    protected override string SkipReason => fixture.SkipReason;

    private protected override SqlSession NewSession() {
        return new SqlSession(new DataSourceSqlDatabase(fixture.DataSource));
    }
}
