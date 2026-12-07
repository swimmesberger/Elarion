using AwesomeAssertions;
using Elarion.Abstractions.Serialization;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>
/// End-to-end tests for the generated <c>[SqlRecord]</c> mappers against real PostgreSQL: every
/// supported value shape round-trips through <c>BindParameters</c> + <c>QueryAsync</c>, the generated
/// constants compose hand-written SQL, interpolation binds parameters (including IN expansion), and
/// the generated DI registration resolves.
/// </summary>
[Trait("Category", "Integration")]
public sealed class SqlMapperIntegrationTests(PostgreSqlSqlMapperFixture fixture)
    : IClassFixture<PostgreSqlSqlMapperFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset FixedInstant = new(2026, 7, 13, 8, 15, 30, TimeSpan.Zero);

    private static readonly SqlItemSqlMapper Mapper = new(CreateJsonSerialization());

    private static IElarionJsonSerialization CreateJsonSerialization() {
        var services = new ServiceCollection();
        services.ConfigureElarionJson(o => o.TypeInfoResolvers.Add(SqlTestJsonContext.Default));
        return services.BuildServiceProvider().GetRequiredService<IElarionJsonSerialization>();
    }

    private static SqlItem NewItem(int index) {
        return new SqlItem {
            Id = Guid.CreateVersion7(),
            Name = $"item-{index}",
            Note = index % 3 == 0 ? null : $"note {index}",
            Quantity = index,
            Sequence = index * 37L,
            Price = 10.25m + index,
            Active = index % 2 == 0,
            CreatedAt = FixedInstant.AddSeconds(index),
            Status = (SqlItemStatus)(index % 3),
            PreviousStatus = index % 4 == 0 ? null : (SqlItemStatus)((index + 1) % 3),
            Payload = index % 5 == 0 ? null : [1, 2, (byte)index],
            DueOn = index % 6 == 0 ? null : new DateOnly(2026, 7, 1).AddDays(index),
            Profile = index % 3 == 0 ? null : new SqlItemProfile { Color = $"color-{index}", Weight = index },
            Transient = "never persisted"
        };
    }

    private async Task<List<SqlItem>> InsertItemsAsync(int count) {
        await using var connection = fixture.CreateConnection();
        var db = connection.AsSqlSession();
        await connection.OpenAsync(Ct);
        await db.ExecuteAsync($"TRUNCATE TABLE sql_items", Ct);

        var items = Enumerable.Range(0, count).Select(NewItem).OrderBy(i => i.Id).ToList();
        foreach (var item in items) {
            await using var command = connection.CreateCommand();
            command.CommandText = SqlItemSqlMapper.Insert;
            Mapper.BindParameters(command, item);
            await command.ExecuteNonQueryAsync(Ct);
        }

        return items;
    }

    [Fact]
    public async Task RoundTrip_AllValueShapes() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var items = await InsertItemsAsync(25);

        await using var connection = fixture.CreateConnection();
        var db = connection.AsSqlSession();
        var read = await db.QueryAsync(
            Mapper,
            $"{SqlItem.Select}",
            Ct);

        read.Should().BeEquivalentTo(items.Select(i => i with { Transient = null }));
    }

    [Fact]
    public async Task Interpolation_BindsScalarsAndExpandsCollections() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var items = await InsertItemsAsync(10);
        var wanted = items.Take(3).Select(i => i.Id).ToArray();
        var minQuantity = -1;

        await using var connection = fixture.CreateConnection();
        var db = connection.AsSqlSession();
        var read = await db.QueryAsync(
            Mapper,
            $"""
             {SqlItem.Select}
             WHERE id IN {wanted} AND quantity > {minQuantity}
             """,
            Ct);

        read.Select(i => i.Id).Should().BeEquivalentTo(wanted);
    }

    [Fact]
    public async Task Interpolation_SqlArray_BindsOneArrayParameterForAny() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var items = await InsertItemsAsync(10);
        var wanted = items.Take(3).Select(i => i.Id).ToArray();

        await using var connection = fixture.CreateConnection();
        var db = connection.AsSqlSession();
        var read = await db.QueryAsync(
            Mapper,
            $"{SqlItem.Select} WHERE id = ANY({SqlArray.Of(wanted)})",
            Ct);

        read.Select(i => i.Id).Should().BeEquivalentTo(wanted);
    }

    [Fact]
    public async Task Interpolation_SqlArray_BindsThroughTheProviderRegistration() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        // AddElarionPostgreSql builds its source with the slim builder, which omits array mappings unless they
        // are enabled — this pins that the registration enables them.
        var items = await InsertItemsAsync(6);
        var sequences = items.Where(i => i.Quantity % 2 == 1).Select(i => i.Sequence).ToList();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSql(fixture.ConnectionString);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ISqlSession>();

        var matched = await db.QueryAsync(
            Mapper, $"{SqlItem.Select} WHERE sequence = ANY({SqlArray.Of(sequences)})", Ct);
        var excluded = await db.ExecuteScalarAsync<long>(
            $"SELECT count(*) FROM sql_items WHERE sequence <> ALL({SqlArray.Of(sequences)})", Ct);

        matched.Select(i => i.Sequence).Should().BeEquivalentTo(sequences);
        excluded.Should().Be(items.Count - sequences.Count);
    }

    [Fact]
    public async Task Interpolation_SqlArray_EmptyArrayKeepsAnyAndAllCorrect() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var items = await InsertItemsAsync(4);
        var none = SqlArray.Of(Array.Empty<Guid>());

        await using var connection = fixture.CreateConnection();
        var db = connection.AsSqlSession();
        var any = await db.ExecuteScalarAsync<long>($"SELECT count(*) FROM sql_items WHERE id = ANY({none})", Ct);
        var all = await db.ExecuteScalarAsync<long>($"SELECT count(*) FROM sql_items WHERE id <> ALL({none})", Ct);

        any.Should().Be(0);
        all.Should().Be(items.Count);
    }

    [Fact]
    public async Task Interpolation_EmptyInList_FailsBeforeTouchingTheDatabase() {
        await using var connection = fixture.CreateConnection();
        var db = connection.AsSqlSession();

        var act = () => db.QueryAsync(
            Mapper,
            $"{SqlItem.Select} WHERE id IN {Array.Empty<Guid>()}",
            Ct);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*empty collection*");
    }

    [Fact]
    public async Task Interpolation_EmptyInList_FailsEvenWhenTheConnectionCannotOpen() {
        // A connection with no connection string can never open, so this proves the build-time guard fires
        // before any connection work — the regression was the connection opening first and its failure
        // (e.g. Docker unavailable on CI, empty fixture connection string) masking the validation error.
        await using var connection = new NpgsqlConnection();
        var db = connection.AsSqlSession();

        var act = () => db.QueryAsync(
            Mapper,
            $"{SqlItem.Select} WHERE id IN {Array.Empty<Guid>()}",
            Ct);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*empty collection*");
    }

    [Fact]
    public async Task FragmentComposition_ReusesWherePiece() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var items = await InsertItemsAsync(10);
        var active = new SqlStatement($"WHERE active = {true}");

        await using var connection = fixture.CreateConnection();
        var db = connection.AsSqlSession();
        var count = await db.ExecuteScalarAsync<long>(
            new SqlStatement($"SELECT count(*) FROM sql_items {active}"), Ct);
        var read = await db.QueryAsync(
            Mapper, new SqlStatement($"{SqlItem.Select} {active} ORDER BY id"), Ct);

        count.Should().Be(items.Count(i => i.Active));
        read.Should().HaveCount((int)count);
        read.Should().OnlyContain(i => i.Active);
    }

    [Fact]
    public async Task QueryFirstOrDefault_MissReturnsNull() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        await InsertItemsAsync(2);

        await using var connection = fixture.CreateConnection();
        var db = connection.AsSqlSession();
        var missing = await db.QueryFirstOrDefaultAsync(
            Mapper, $"{SqlItem.Select} WHERE id = {Guid.NewGuid()}", Ct);

        missing.Should().BeNull();
    }

    [Fact]
    public async Task Execute_UpdatesRows() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var items = await InsertItemsAsync(5);
        var target = items[2];

        await using var connection = fixture.CreateConnection();
        var db = connection.AsSqlSession();
        var affected = await db.ExecuteAsync(
            $"UPDATE sql_items SET name = {"renamed"} WHERE id = {target.Id}", Ct);
        var renamed = await db.QueryFirstOrDefaultAsync(
            Mapper, $"{SqlItem.Select} WHERE id = {target.Id}", Ct);

        affected.Should().Be(1);
        renamed!.Name.Should().Be("renamed");
    }

    [Fact]
    public async Task PositionalRecord_RoundTrips() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var row = new SqlPositionalRow(Guid.CreateVersion7(), "row-1", 7);

        await using var connection = fixture.CreateConnection();
        var db = connection.AsSqlSession();
        await connection.OpenAsync(Ct);
        await db.ExecuteAsync($"TRUNCATE TABLE sql_positional_row", Ct);
        await using (var command = connection.CreateCommand()) {
            command.CommandText =
                $"INSERT INTO {SqlPositionalRowSqlMapper.TableName} ({SqlPositionalRowSqlMapper.Columns.All}) "
                + $"VALUES ({SqlPositionalRowSqlMapper.Columns.AllParameters})";
            SqlPositionalRowSqlMapper.Instance.BindParameters(command, row);
            await command.ExecuteNonQueryAsync(Ct);
        }

        // Self-mapping happy path: the row type resolves its own mapper — no mapper argument.
        var read = await db.QueryAsync<SqlPositionalRow>($"{SqlPositionalRow.Select}", Ct);

        read.Should().Equal(row);
    }

    [Fact]
    public async Task SelfMapping_ResolvesMapperFromRowType() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var row = new SqlPositionalRow(Guid.CreateVersion7(), "self-mapped", 3);
        await using var connection = fixture.CreateConnection();
        var db = connection.AsSqlSession();
        await connection.OpenAsync(Ct);
        await db.ExecuteAsync($"TRUNCATE TABLE sql_positional_row", Ct);
        await using (var command = connection.CreateCommand()) {
            command.CommandText = SqlPositionalRowSqlMapper.Insert;
            SqlPositionalRowSqlMapper.Instance.BindParameters(command, row);
            await command.ExecuteNonQueryAsync(Ct);
        }

        // db.QueryAsync<T>(...) with no mapper, and the generated Select/Table fragments (no :raw).
        var list = await db.QueryAsync<SqlPositionalRow>(
            $"{SqlPositionalRow.Select} WHERE label = {row.Label}", Ct);
        var one = await db.QueryFirstOrDefaultAsync<SqlPositionalRow>(
            $"SELECT count, label, id FROM {SqlPositionalRow.Table} WHERE id = {row.Id}", Ct);

        list.Should().Equal(row);
        one.Should().Be(row);
    }

    [Fact]
    public async Task WriteTier_InsertInsertManyAndQueryHelpers() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        await using var connection = fixture.CreateConnection();
        var db = connection.AsSqlSession();
        await connection.OpenAsync(Ct);
        await db.ExecuteAsync($"TRUNCATE TABLE sql_positional_row", Ct);

        // Single-row insert via the generated full-row INSERT — no command/parameter ceremony.
        var first = new SqlPositionalRow(Guid.CreateVersion7(), "a", 1);
        // A record without [SqlGenerated] columns gets back the row it inserted.
        var inserted = await db.InsertAsync(first, cancellationToken: Ct);
        inserted.Should().Be(first);

        // Batch insert owns the transaction + reused command; the suffix composes ON CONFLICT.
        var batch = new[] {
            first, // duplicate PK — ON CONFLICT DO NOTHING skips it
            new SqlPositionalRow(Guid.CreateVersion7(), "b", 2),
            new SqlPositionalRow(Guid.CreateVersion7(), "c", 3)
        };
        var written = await db.InsertManyAsync(batch, " ON CONFLICT DO NOTHING", cancellationToken: Ct);
        written.Should().Be(2, "the duplicate primary key inserts nothing");

        // Single-row query helper — one match.
        var single = await db.QuerySingleOrDefaultAsync<SqlPositionalRow>(
            $"{SqlPositionalRow.Select} WHERE id = {first.Id}", Ct);
        single.Should().Be(first);

        // Single-row helper throws when the query returns more than one row.
        var act = () => db.QuerySingleOrDefaultAsync<SqlPositionalRow>($"{SqlPositionalRow.Select}", Ct);
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*more than one row*");

        // Streaming — unbuffered enumeration of all rows.
        var streamed = new List<SqlPositionalRow>();
        await foreach (var r in db.QueryUnbufferedAsync<SqlPositionalRow>(
                           $"{SqlPositionalRow.Select} ORDER BY count", Ct))
            streamed.Add(r);

        streamed.Select(r => r.Count).Should().Equal(1, 2, 3);
    }

    [Fact]
    public async Task InsertMany_WithAutoPrepare_BindsEachRowsValues() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        // Npgsql auto-prepares a statement once it has run Min Usages times; every later batch then
        // executes the prepared statement, which must still carry each row's own values.
        var builder = new NpgsqlConnectionStringBuilder(fixture.ConnectionString) {
            MaxAutoPrepare = 16, AutoPrepareMinUsages = 2
        };
        await using var connection = new NpgsqlConnection(builder.ConnectionString);
        var db = connection.AsSqlSession();
        await connection.OpenAsync(Ct);
        await db.ExecuteAsync($"TRUNCATE TABLE sql_positional_row", Ct);

        var expected = new List<SqlPositionalRow>();
        for (var batchIndex = 0; batchIndex < 3; batchIndex++) {
            var batch = Enumerable.Range(0, 3)
                .Select(i => new SqlPositionalRow(Guid.CreateVersion7(), $"row-{batchIndex}-{i}", batchIndex * 10 + i))
                .ToArray();
            var written = await db.InsertManyAsync(batch, " ON CONFLICT DO NOTHING", cancellationToken: Ct);
            written.Should().Be(batch.Length, $"batch {batchIndex} holds only distinct rows");
            expected.AddRange(batch);
        }

        var stored = await db.QueryAsync<SqlPositionalRow>($"{SqlPositionalRow.Select} ORDER BY count", Ct);
        stored.Should().Equal(expected);
    }

    [Fact]
    public void GeneratedRegistration_ResolvesMappers() {
        var services = new ServiceCollection();
        services.ConfigureElarionJson(o => o.TypeInfoResolvers.Add(SqlTestJsonContext.Default));
        services.AddElarionSqlMappers();
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<ISqlRowMapper<SqlItem>>().Should().BeOfType<SqlItemSqlMapper>();
        provider.GetRequiredService<ISqlRowMapper<SqlPositionalRow>>()
            .Should().BeSameAs(SqlPositionalRowSqlMapper.Instance);
        // The archived row of a record with an archive table (spec 0028) is registered with its record.
        provider.GetRequiredService<ISqlRowMapper<ArchiveOrderArchived>>()
            .Should().BeSameAs(ArchiveOrderArchivedSqlMapper.Instance);
    }

    [Fact]
    public void GeneratedConstants_MatchConventions() {
        SqlItemSqlMapper.TableName.Should().Be("sql_items");
        SqlItemSqlMapper.Insert.Should().StartWith("INSERT INTO sql_items (id, name, note_text,");
        SqlItemSqlMapper.Select.Should().StartWith("SELECT id, name, note_text,").And.EndWith("FROM sql_items");
        SqlItemSqlMapper.Columns.AllAssignments.Should().Contain("note_text = @note_text");
        SqlItemSqlMapper.Columns.Note.Should().Be("note_text", "[SqlColumn] overrides the snake_case default");
        SqlItemSqlMapper.Columns.CreatedAt.Should().Be("created_at");
        SqlItemSqlMapper.Columns.All.Should().NotContain("transient", "[SqlIgnore] excludes the property");
        SqlItemSqlMapper.Columns.All.Should().NotContain("is_named", "derived members are skipped");
        SqlPositionalRowSqlMapper.TableName.Should().Be("sql_positional_row");
    }
}
