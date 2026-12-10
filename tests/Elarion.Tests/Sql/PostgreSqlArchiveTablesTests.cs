using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Sql;
using Elarion.Tests.Infrastructure;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>
/// Docker-gated PostgreSQL fixture for the archive tables: creates the live tables and their archives once, each
/// archive as the documentation shows it (<c>LIKE</c> the live table, and the stamp).
/// </summary>
public sealed class PostgreSqlArchiveTablesFixture : IAsyncLifetime {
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

            await using var command = _dataSource.CreateCommand(
                """
                CREATE TABLE archive_orders (
                    id uuid PRIMARY KEY,
                    customer text NOT NULL,
                    status text NOT NULL,
                    shipped_at timestamptz NULL,
                    version int NOT NULL
                );
                CREATE TABLE archive_orders_archive (LIKE archive_orders, archived_at timestamptz NOT NULL, archived_by text NULL);
                CREATE TABLE archive_order_notes (order_id uuid NOT NULL REFERENCES archive_orders (id), text text NOT NULL);

                CREATE TABLE archive_order_lines (
                    order_id uuid NOT NULL,
                    line int NOT NULL,
                    sku text NOT NULL,
                    PRIMARY KEY (order_id, line)
                );
                CREATE TABLE archive_order_lines_archive (LIKE archive_order_lines, archived_at timestamptz NOT NULL, archived_by text NULL);

                CREATE TABLE archive_events (
                    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                    name text NOT NULL,
                    source text NOT NULL DEFAULT 'system',
                    name_length int GENERATED ALWAYS AS (length(name)) STORED
                );
                CREATE TABLE archive_events_history (LIKE archive_events, archived_at timestamptz NOT NULL, archived_by text NULL);

                CREATE TABLE archive_documents (id uuid PRIMARY KEY, title text NOT NULL);
                CREATE TABLE archive_documents_archive (LIKE archive_documents, archived_at timestamptz NOT NULL, archived_by text NULL);
                """);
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

/// <summary>The acceptance scenarios of spec 0028 on PostgreSQL, and the one with an <c>xmin</c> version.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlArchiveTablesTests(PostgreSqlArchiveTablesFixture fixture)
    : SqlArchiveTablesTests, IClassFixture<PostgreSqlArchiveTablesFixture> {
    protected override bool IsAvailable => fixture.IsAvailable;

    protected override string SkipReason => fixture.SkipReason;

    private protected override SqlSession NewSession() {
        return new SqlSession(new DataSourceSqlDatabase(fixture.DataSource));
    }

    [Fact]
    public async Task ArchiveRow_XminVersion_MovesTheRowWithoutTheSystemColumn_AndRefusesAStaleOne() {
        SkipUnlessAvailable();
        await using var session = NewSession();
        var stored = await session.InsertAsync(new ArchiveDocument { Id = Guid.CreateVersion7(), Title = "draft" }, Ct);
        var stale = await session.InsertAsync(new ArchiveDocument { Id = Guid.CreateVersion7(), Title = "draft" }, Ct);
        (await session.UpdateAsync(stale, ArchiveDocument.Set.Title("changed"))).IsSuccess.Should().BeTrue();

        var archived = await session.ArchiveAsync(stored, new SqlArchiveStamp(Now(), "ada"), Ct);
        var refused = await session.ArchiveAsync(stale, new SqlArchiveStamp(Now(), "ada"), Ct);

        archived.IsSuccess.Should().BeTrue();
        refused.Error!.Code.Should().Be(ErrorCodes.ConcurrencyConflict);
        var row = (await session.FindArchivedAsync(ArchiveDocument.ByKey(stored.Id), Ct)).Should().ContainSingle().Which;
        row.ArchiveDocument.Title.Should().Be("draft");
        (await session.RestoreAsync(ArchiveDocument.ByKey(stored.Id), Ct)).Should().BeTrue();
        (await session.FindAsync(ArchiveDocument.ByKey(stored.Id), Ct))!.Title.Should().Be("draft");
    }
}
