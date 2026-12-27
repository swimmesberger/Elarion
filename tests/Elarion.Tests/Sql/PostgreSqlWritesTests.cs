using AwesomeAssertions;
using Elarion.Abstractions.Pipeline;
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
            await using var command = _dataSource.CreateCommand(SqlWritesTests.Schema +
                """

                CREATE TABLE write_meters (
                    id uuid PRIMARY KEY,
                    label text NOT NULL UNIQUE,
                    hits int NOT NULL,
                    note text NULL
                );
                CREATE TABLE write_codes (code character(8) PRIMARY KEY, text text NOT NULL);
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

/// <summary>Spec 0040 on PostgreSQL: the shared scenarios.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlWritesTests(PostgreSqlWritesFixture fixture)
    : SqlWritesTests, IClassFixture<PostgreSqlWritesFixture> {
    protected override bool IsAvailable => fixture.IsAvailable;

    protected override string SkipReason => fixture.SkipReason;

    private protected override SqlSession NewSession() {
        return new SqlSession(new DataSourceSqlDatabase(fixture.DataSource));
    }

    private static WriteMeter Meter(string label, int hits, string? note = null) {
        return new WriteMeter { Id = Guid.CreateVersion7(), Label = label, Hits = hits, Note = note };
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpsertMany_WithAClause_MatchesAnotherColumn_AndTakesTheColumnsItNames(bool stream) {
        // Spec 0140, FR-008: the stored row keeps its key and the columns the clause leaves out.
        SkipUnlessAvailable();
        var prefix = stream ? "ucs-" : "ucl-";
        await using var session = NewSession();
        var stored = await session.InsertAsync(Meter(prefix + "a", 1, "old"), Ct);
        WriteMeter[] rows = [Meter(prefix + "b", 5, "new"), Meter(prefix + "a", 5, "new")];

        var written = stream
            ? await session.UpsertManyAsync(StreamAsync(rows), $"ORDER BY label ON CONFLICT (label) DO UPDATE SET note = EXCLUDED.note", Ct)
            : await session.UpsertManyAsync(rows, $"ORDER BY label ON CONFLICT (label) DO UPDATE SET note = EXCLUDED.note", Ct);

        written.Should().Be(2);
        (await session.QueryAsync<WriteMeter>($"{WriteMeter.Select} WHERE label LIKE {prefix + "%"} ORDER BY label", Ct))
            .Should().Equal(stored with { Note = "new" }, rows[0]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpsertMany_WithAClause_BindsItsValues_AndLeavesARowItsConditionTurnsDown(bool stream) {
        SkipUnlessAvailable();
        var prefix = stream ? "uvs-" : "uvl-";
        await using var session = NewSession();
        await session.InsertManyAsync([Meter(prefix + "a", 1), Meter(prefix + "b", 10)], Ct);
        WriteMeter[] rows = [Meter(prefix + "a", 2), Meter(prefix + "b", 2), Meter(prefix + "c", 2)];
        var (note, limit) = ("it's {counted}", 5);
        SqlStatement clause = new($"""
             ON CONFLICT (label) DO UPDATE SET hits = {WriteMeter.Table}.hits + EXCLUDED.hits, note = {note}
             WHERE {WriteMeter.Table}.hits < {limit}
             """);

        var written = stream
            ? await session.UpsertManyAsync(StreamAsync(rows), clause, Ct)
            : await session.UpsertManyAsync(rows, clause, Ct);

        written.Should().Be(2);
        (await session.QueryAsync<WriteMeter>($"{WriteMeter.Select} WHERE label LIKE {prefix + "%"} ORDER BY label", Ct))
            .Select(row => (row.Hits, row.Note)).Should().Equal((3, note), (10, null), (2, null));
    }

    [Fact]
    public async Task UpsertMany_WithAClause_OfAVersionedRecord_WritesTheVersionItSays() {
        SkipUnlessAvailable();
        await using var session = NewSession();
        var client = new WriteClient {
            Id = Guid.CreateVersion7(), Email = "upc@example.com", Handle = "upc", Name = "Before", Version = 4
        };
        await session.InsertManyAsync([client], Ct);

        await session.UpsertManyAsync([client with { Name = "After", Version = 0 }],
            $"ON CONFLICT (id) DO UPDATE SET name = EXCLUDED.name, version = {WriteClient.Table}.version + 1", Ct);

        (await session.FindAsync(WriteClient.ByKey(client.Id), Ct)).Should().Be(client with { Name = "After", Version = 5 });
    }

    [Fact]
    public async Task UpsertMany_KeysOnlyTheDatabaseTakesForEqual_AreRefused_AndNothingIsStored() {
        SkipUnlessAvailable();
        await using var session = NewSession();
        WriteCode[] rows = [new() { Code = "a", Text = "1" }, new() { Code = "b", Text = "1" }, new() { Code = "a ", Text = "2" }];

        foreach (var upsert in new[] {
                     async () => await session.UpsertManyAsync(rows, Ct),
                     async () => await session.UpsertManyAsync(StreamAsync(rows), Ct)
                 }) {
            var refused = (await upsert.Should().ThrowAsync<ArgumentException>()).Which;
            refused.ParamName.Should().Be("rows");
            refused.InnerException.Should().BeOfType<PostgresException>().Which.SqlState.Should().Be("21000");
        }

        (await session.QueryValueAsync<long>($"SELECT count(*) FROM {WriteCode.Table}", Ct)).Should().Be(0);
    }

    [Fact]
    public async Task UpsertMany_OppositeOrdersAtTheSameTime_DoNotDeadlock() {
        // Spec 0140, FR-007: each write locks its rows in the order of the key.
        SkipUnlessAvailable();
        var rows = Enumerable.Range(0, 3_000).Select(i => new WriteSetting { Name = $"upd-{i:D5}", Value = "0" }).ToArray();
        await using (var setup = NewSession()) await setup.InsertManyAsync(rows, Ct);

        await Task.WhenAll(Enumerable.Range(0, 4).Select(async writer => {
            var own = writer % 2 == 0 ? rows : [.. rows.Reverse()];
            for (var round = 0; round < 5; round++) {
                await using var session = NewSession();
                (await session.UpsertManyAsync(own, Ct)).Should().Be(rows.Length);
            }
        }));
    }

    [Fact]
    public async Task CopyIn_AStream_ReadsTheNextRowOnlyAfterItWroteTheOneBefore() {
        // Spec 0091, FR-020: 200,000 rows of about 1 KB pass through without being held.
        SkipUnlessAvailable();
        const int count = 200_000;
        var name = "flat-" + new string('x', 1_000);
        await using var session = NewSession();
        IUnitOfWork unitOfWork = session;
        await using (await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct)) {
            var peak = 0L;
            var before = GC.GetTotalMemory(forceFullCollection: true);

            (await session.CopyInAsync(RowsAsync(), Ct)).Should().Be(count);

            // What the rows would take if they were held: 200 MB of names alone.
            peak.Should().BeLessThan(20_000_000);

            async IAsyncEnumerable<WriteCopy> RowsAsync() {
                for (var i = 0; i < count; i++) {
                    if (i % 50_000 == 49_999) peak = Math.Max(peak, GC.GetTotalMemory(forceFullCollection: true) - before);
                    await Task.CompletedTask;
                    yield return new WriteCopy { Id = Guid.CreateVersion7(), Name = string.Concat(name, "-") };
                }
            }
        }
    }
}
