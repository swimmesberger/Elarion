using AwesomeAssertions;
using Elarion.Abstractions.Paging;
using Elarion.Paging;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Elarion.Tests.Infrastructure;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>Docker-gated PostgreSQL fixture for paging on the session: the orders table with an index on its sort.</summary>
public sealed class PostgreSqlPagingFixture : IAsyncLifetime {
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
                CREATE TABLE paging_orders (
                    id uuid PRIMARY KEY,
                    batch text NOT NULL,
                    customer text NOT NULL,
                    amount int NOT NULL,
                    created_at timestamptz NOT NULL,
                    status text NOT NULL,
                    priority int NOT NULL,
                    rush boolean NOT NULL,
                    note text NULL
                );
                CREATE INDEX paging_orders_batch_created ON paging_orders (batch, created_at, id);
                CREATE TABLE paging_listings (
                    id uuid PRIMARY KEY,
                    batch text NOT NULL,
                    name text NOT NULL,
                    field_values jsonb NULL
                );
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

/// <summary>The acceptance scenarios of spec 0031 on PostgreSQL, and the seek an index serves.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlPagingTests(PostgreSqlPagingFixture fixture)
    : SqlPagingTests, IClassFixture<PostgreSqlPagingFixture> {
    protected override bool IsAvailable => fixture.IsAvailable;

    protected override string SkipReason => fixture.SkipReason;

    protected override int StatementsOfAnEmptyOffsetPage => 2;

    private protected override SqlSession NewSession() {
        return new SqlSession(new DataSourceSqlDatabase(fixture.DataSource, PostgreSqlBatchDriver.Instance));
    }

    [Fact]
    public async Task KeysetPage_OneDirection_SeeksWithARowValueTheIndexServes() {
        SkipUnlessAvailable();
        var sort = SqlSortMap<PagingOrder>
            .CreateBuilder("createdAt", PagingOrder.SortBy.CreatedAt)
            .ThenBy(PagingOrder.SortBy.Id)
            .Build();
        var batch = "plan" + Guid.CreateVersion7().ToString("N");
        await using var session = NewSession();
        var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        await session.InsertManyAsync(Enumerable.Range(0, 2000).Select(i => new PagingOrder {
            Id = new PagingOrderId(Guid.CreateVersion7()),
            Batch = batch,
            Customer = "c",
            Amount = i,
            CreatedAt = start.AddSeconds(i)
        }), cancellationToken: Ct);
        await session.ExecuteAsync($"ANALYZE paging_orders", Ct);
        var first = await session.QueryKeysetPageAsync<PagingOrder>(
            $"{PagingOrder.Select} WHERE batch = {batch}", new KeysetPageRequest { Size = 10 }, sort, cancellationToken: Ct);

        var listener = new PlanListener(batch);
        using (SqlCommandListeners.Add(listener))
            await session.QueryKeysetPageAsync<PagingOrder>(
                $"{PagingOrder.Select} WHERE batch = {batch}",
                new KeysetPageRequest { After = first.EndCursor, Size = 10 }, sort, cancellationToken: Ct);

        listener.Text.Should().Contain("WHERE (created_at, id) > (@p1, @p2)");
        listener.Text.Should().Contain("ORDER BY created_at ASC, id ASC LIMIT @p3");
        // The derived table is flattened: the index on (batch, created_at, id) serves the filter, the seek and the order.
        await using var explain = fixture.DataSource.CreateCommand("EXPLAIN " + listener.Text);
        foreach (var (name, value) in listener.Parameters) explain.Parameters.AddWithValue(name, value ?? DBNull.Value);
        var plan = new System.Text.StringBuilder();
        await using (var reader = await explain.ExecuteReaderAsync(Ct))
            while (await reader.ReadAsync(Ct))
                plan.AppendLine(reader.GetString(0));

        plan.ToString().Should().Contain("paging_orders_batch_created").And.NotContain("Sort");
    }

    // Spec 0087: a family key over a value of a jsonb column, which the list's statement computes as its sort column.
    private static readonly SqlSortMap<PagingListing> ListingSort = SqlSortMap<PagingListing>
        .CreateBuilder("name", PagingListing.SortBy.Name).ThenBy(PagingListing.SortBy.Id)
        .AddFamily("field:").ThenBy(PagingListing.SortBy.Id)
        .Build();

    [Fact]
    public async Task Pages_FamilyKeyOverAJsonMember_OrderByTheFieldTheSortNames() {
        SkipUnlessAvailable();
        var batch = "fields" + Guid.CreateVersion7().ToString("N");
        // The run-time definitions: the name a client sorts by, and the key the value is stored under.
        var fields = new Dictionary<string, string> { ["built"] = "f1", ["area"] = "f2" };
        await using var session = NewSession();
        foreach (var (name, values) in new[] {
                     ("d", """{"f1":"1990","f2":"80"}"""), ("a", """{"f1":"1975"}"""), ("c", null),
                     ("b", """{"f1":"2001","f2":"95"}""")
                 })
            await session.ExecuteAsync(
                $"INSERT INTO paging_listings (id, batch, name, field_values) VALUES ({Guid.CreateVersion7()}, {batch}, {name}, {values}::jsonb)",
                Ct);

        // The one field the sort names, read when the sort is validated, so the statement computes its value.
        string? sorted = null;
        var sort = ListingSort.WithFamily("field:", name => {
            if (!fields.TryGetValue(name, out var key) || (sorted is not null && sorted != key)) return null;

            sorted = key;
            return PagingListing.SortBy.FieldSort;
        });

        sort.Validate("-field:built").Should().BeNull();
        SqlStatement Listings() {
            return new SqlStatement(
                $"SELECT id, batch, name, coalesce((field_values ->> {sorted ?? ""})::numeric, 0) AS field_sort FROM paging_listings WHERE batch = {batch}");
        }

        var offset = await session.QueryOffsetPageAsync(
            Listings(), new OffsetPageRequest { Page = 1, Size = 10, Sort = "-field:built" }, sort, cancellationToken: Ct);
        var first = await session.QueryKeysetPageAsync(
            Listings(), new KeysetPageRequest { Size = 2 }, sort, "-field:built", cancellationToken: Ct);
        var second = await session.QueryKeysetPageAsync(
            Listings(), new KeysetPageRequest { After = first.EndCursor, Size = 2 }, sort, "-field:built", cancellationToken: Ct);

        offset.Items.Select(static row => row.Name).Should().Equal("b", "d", "a", "c");
        first.Items.Select(static row => row.Name).Should().Equal("b", "d");
        second.Items.Select(static row => row.Name).Should().Equal("a", "c");
        // One computed column holds one field: a second field in the same sort is refused.
        sort.Validate("-field:built,field:area").Should().NotBeNull();
    }

    // The listeners are process-wide: keep only this test's statement, the one that binds its batch.
    private sealed class PlanListener(string batch) : ISqlCommandListener {
        public string Text { get; private set; } = "";

        public List<(string Name, object? Value)> Parameters { get; } = [];

        public void OnCommand(System.Data.Common.DbCommand command) {
            var parameters = new List<(string Name, object? Value)>();
            var ours = false;
            foreach (System.Data.Common.DbParameter parameter in command.Parameters) {
                parameters.Add((parameter.ParameterName, parameter.Value));
                ours |= Equals(parameter.Value, batch);
            }

            if (!ours) return;
            lock (Parameters) {
                Text = command.CommandText;
                Parameters.Clear();
                Parameters.AddRange(parameters);
            }
        }
    }
}

/// <summary>
/// A row of a list sorted by a value known only at run time (spec 0087): <see cref="FieldSort"/> is no stored column but
/// the value the list's statement computes from the row's jsonb member, which a sort key family orders by.
/// </summary>
[SqlRecord("paging_listings")]
public sealed partial record PagingListing {
    [SqlKey] public required Guid Id { get; init; }

    public required string Batch { get; init; }

    public required string Name { get; init; }

    public required decimal FieldSort { get; init; }
}
