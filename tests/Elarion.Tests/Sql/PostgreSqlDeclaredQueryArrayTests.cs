using System.Data.Common;
using AwesomeAssertions;
using Elarion.Migrations;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>
/// The acceptance scenarios of spec 0102 (array parameters in declared queries) that run, on PostgreSQL through the data
/// source <c>AddElarionPostgreSql</c> builds, as an application has it.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlDeclaredQueryArrayTests(PostgreSqlKeyStatementsFixture fixture)
    : IClassFixture<PostgreSqlKeyStatementsFixture>, IAsyncLifetime {
    private static readonly DateTimeOffset Early = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private ServiceProvider? _services;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private NpgsqlDataSource DataSource => _services!.GetRequiredService<NpgsqlDataSource>();

    public ValueTask InitializeAsync() {
        if (fixture.IsAvailable) {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddElarionPostgreSql(fixture.ConnectionString);
            _services = services.BuildServiceProvider();
        }

        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync() {
        if (_services is not null) await _services.DisposeAsync();
    }

    private SqlSession NewSession() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        return new SqlSession(new DataSourceSqlDatabase(DataSource));
    }

    private static string Customer() {
        return "a" + Guid.CreateVersion7().ToString("N");
    }

    // An open order, and one shipped early.
    private static async Task<(KeyOrder Open, KeyOrder Shipped)> StoreAsync(SqlSession session, string customer) {
        var open = await session.InsertAsync(new KeyOrder { Id = Guid.CreateVersion7(), Customer = customer }, Ct);
        var shipped = await session.InsertAsync(new KeyOrder {
            Id = Guid.CreateVersion7(), Customer = customer, Status = KeyOrderStatus.Shipped, ShippedAt = Early
        }, Ct);
        return (open, shipped);
    }

    [Fact]
    public async Task EveryCollection_SelectsTheRowsOfItsValues_AsSqlArrayDoes() {
        await using var session = NewSession();
        var (open, shipped) = await StoreAsync(session, Customer());
        await StoreAsync(session, Customer());
        Guid[] ids = [shipped.Id, open.Id, Guid.CreateVersion7()];
        var expected = await session.QueryAsync<KeyOrder>(
            $"{KeyOrder.Select} WHERE id = ANY({SqlArray.Of(ids)}) ORDER BY id", Ct);

        expected.Should().BeEquivalentTo([open, shipped]);
        (await session.RunAsync(KeyOrderArrayQueries.InArray(ids), Ct)).Should().Equal(expected);
        (await session.RunAsync(KeyOrderArrayQueries.InList([.. ids]), Ct)).Should().Equal(expected);
        (await session.RunAsync(KeyOrderArrayQueries.InReadOnlyList(ids.ToList()), Ct)).Should().Equal(expected);
        (await session.RunAsync(KeyOrderArrayQueries.InCollection(ids.ToHashSet()), Ct)).Should().Equal(expected);
    }

    [Fact]
    public async Task TypedIds_Enums_AndInstants_BindAsTheirColumnsStoreThem() {
        await using var session = NewSession();
        var (open, shipped) = await StoreAsync(session, Customer());

        var found = await session.RunAsync(KeyOrderArrayQueries.OfTyped(
            [new TypedOrderId(open.Id), new TypedOrderId(shipped.Id)], [KeyOrderStatus.Shipped, KeyOrderStatus.Open],
            [Early.ToOffset(TimeSpan.FromHours(5))]), Ct);

        found.Should().Equal(shipped);
    }

    [Fact]
    public async Task AnEmptyArray_MatchesNothing_AndNotAll_MatchesEverything() {
        await using var session = NewSession();
        var customer = Customer();
        var (open, shipped) = await StoreAsync(session, customer);

        (await session.RunAsync(KeyOrderArrayQueries.InArray([]), Ct)).Should().BeEmpty();
        (await session.RunAsync(KeyOrderArrayQueries.InList([]), Ct)).Should().BeEmpty();
        (await session.RunAsync(KeyOrderArrayQueries.Except(customer, []), Ct)).Should().BeEquivalentTo([open, shipped]);
        (await session.RunAsync(KeyOrderArrayQueries.Except(customer, [KeyOrderStatus.Open]), Ct)).Should().Equal(shipped);
    }

    [Fact]
    public async Task TheArrayOperators_TakeAnArrayParameter() {
        await using var session = NewSession();
        var customer = Customer();
        var (open, _) = await StoreAsync(session, customer);

        (await session.RunAsync(KeyOrderArrayQueries.Matching(open.Id, [customer, "Open"], [customer, "other"], ["x", customer]), Ct))
            .Should().Be(open.Id);
        (await session.RunAsync(KeyOrderArrayQueries.Matching(open.Id, [customer, "Shipped"], [customer], [customer]), Ct))
            .Should().BeNull();
    }

    [Fact]
    public async Task Unnest_InsertsARowPerElement_ANullElementAsNull() {
        await using var session = NewSession();
        var customer = Customer();
        TypedOrderId[] ids = [TypedOrderId.New(), TypedOrderId.New(), TypedOrderId.New()];

        var inserted = await session.RunAsync(KeyOrderArrayQueries.InsertAll(customer, ids,
            [KeyOrderStatus.Open, KeyOrderStatus.Shipped, KeyOrderStatus.Shipped],
            [null, Early.ToOffset(TimeSpan.FromHours(-3)), null]), Ct);

        inserted.Should().Be(3);
        var rows = await session.RunAsync(KeyOrderArrayQueries.Search(customer, null), Ct);
        rows.Select(static row => (row.Id, row.Status, row.ShippedAt)).Should().BeEquivalentTo([
            (ids[0].Value, KeyOrderStatus.Open, null),
            (ids[1].Value, KeyOrderStatus.Shipped, (DateTimeOffset?)Early),
            (ids[2].Value, KeyOrderStatus.Shipped, null)
        ]);
    }

    [Fact]
    public async Task ANullableArray_LeavesItsFilterOut_WhenNull_AndMatchesNothing_WhenEmpty() {
        await using var session = NewSession();
        var customer = Customer();
        var (open, shipped) = await StoreAsync(session, customer);
        var cases = new (KeyOrderStatus[]? Statuses, KeyOrder[] Expected)[] {
            (null, [open, shipped]), ([], []), ([KeyOrderStatus.Shipped], [shipped]),
            ([KeyOrderStatus.Open, KeyOrderStatus.Shipped], [open, shipped])
        };

        foreach (var (statuses, expected) in cases) {
            var listener = new Listener(customer);
            using (SqlCommandListeners.Add(listener))
                (await session.RunAsync(KeyOrderArrayQueries.Search(customer, statuses), Ct)).Should().BeEquivalentTo(expected);

            listener.Text.Should().Contain(statuses is null ? "AND (TRUE)" : "AND (status = ANY(@statuses))");
            (await session.RunAsync(KeyOrderArrayQueries.SearchAsWritten(customer, statuses), Ct)).Should().BeEquivalentTo(expected);
        }
    }

    [Fact]
    public async Task ANullForAnArrayThatIsNotNullable_IsRefused_AndTheSessionGoesOn() {
        await using var session = NewSession();
        var read = () => session.RunAsync(KeyOrderArrayQueries.InArray(null!), Ct);

        await read.Should().ThrowAsync<ArgumentNullException>().WithParameterName("ids");
        (await session.RunAsync(KeyOrderArrayQueries.InArray([]), Ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task AList_IsTakenWhenTheMethodIsCalled_NotWhenItRuns() {
        await using var session = NewSession();
        var (open, shipped) = await StoreAsync(session, Customer());
        List<Guid> ids = [open.Id];

        var query = KeyOrderArrayQueries.InList(ids);
        ids.Add(shipped.Id);

        (await session.RunAsync(query, Ct)).Should().ContainSingle().Which.Id.Should().Be(open.Id);
    }

    [Fact]
    public async Task AnArray_IsNotCopied_UnlessTheCallerCopiesIt() {
        await using var session = NewSession();
        var (open, shipped) = await StoreAsync(session, Customer());
        Guid[] ids = [open.Id];

        var held = KeyOrderArrayQueries.InArray(ids);
        var copied = KeyOrderArrayQueries.InArray(ids.ToArray());
        ids[0] = shipped.Id;

        (await session.RunAsync(held, Ct)).Should().ContainSingle().Which.Id.Should().Be(shipped.Id);
        (await session.RunAsync(copied, Ct)).Should().ContainSingle().Which.Id.Should().Be(open.Id);
    }

    [Fact]
    public async Task EveryElementType_BindsAsItsArrayType_AndNullElementsAsNull() {
        await using var session = NewSession();

        (await session.RunAsync(KeyOrderArrayQueries.Types([true], [1], [1], [1], [1], [1], [1], ["a"], [[1, 2]],
                [new DateOnly(2026, 1, 1)], [new TimeOnly(1, 0)], [TimeSpan.FromHours(1)],
                [new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)]), Ct))
            .Should().Be("boolean[] smallint[] integer[] bigint[] real[] double precision[] numeric[] text[] bytea[] "
                         + "date[] time without time zone[] interval[] timestamp with time zone[]");
        (await session.RunAsync(KeyOrderArrayQueries.NullElements([1, null], ["a", null], [null, KeyOrderStatus.Shipped],
                [TypedPriority.High, null], [new CustomerCode("C-1"), null]), Ct))
            .Should().Be("1,null a,null null,Shipped 2,null C-1,null");
    }

    [Fact]
    public async Task ArraysOfAnyLength_AndANullOne_RunAsOnePreparedStatement() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var builder = new NpgsqlSlimDataSourceBuilder(fixture.ConnectionString);
        builder.EnableArrays();
        builder.ConnectionStringBuilder.MaxAutoPrepare = 8;
        builder.ConnectionStringBuilder.AutoPrepareMinUsages = 2;
        await using var dataSource = builder.Build();
        await using var connection = await dataSource.OpenConnectionAsync(Ct);
        var db = connection.AsSqlSession();
        KeyOrderStatus[]?[] runs = [
            [], [KeyOrderStatus.Open], null, [KeyOrderStatus.Open, KeyOrderStatus.Shipped], null, [KeyOrderStatus.Shipped]
        ];

        foreach (var statuses in runs) await db.RunAsync(KeyOrderArrayQueries.SearchAsWritten("nobody", statuses), Ct);

        await using var prepared = new NpgsqlCommand(
            "SELECT parameter_types::text, generic_plans + custom_plans FROM pg_prepared_statements WHERE statement LIKE '%key_orders%'",
            connection);
        await using var reader = await prepared.ExecuteReaderAsync(Ct);
        (await reader.ReadAsync(Ct)).Should().BeTrue();
        reader.GetString(0).Should().Be("{text,text[]}");
        // Prepared at the second use of the one statement; an untyped null would have been another statement.
        reader.GetInt64(1).Should().Be(runs.Length - 1);
        (await reader.ReadAsync(Ct)).Should().BeFalse();
    }

    [Fact]
    public async Task AListener_SeesTheQueryAsWritten_WithItsArrayAsOneParameter() {
        await using var session = NewSession();
        var customer = Customer();
        var listener = new Listener(customer);
        using (SqlCommandListeners.Add(listener))
            await session.RunAsync(KeyOrderArrayQueries.Except(customer, [KeyOrderStatus.Open, KeyOrderStatus.Shipped]), Ct);

        listener.Text.Should().Contain("WHERE customer = @customer AND status <> ALL(@statuses)");
        listener.Values.Should().HaveCount(2);
        listener.Values[1].Should().BeOfType<string[]>().Which.Should().Equal("Open", "Shipped");
    }

    [Fact]
    public async Task DbSnapshot_DescribesAQueryOfAnArray_AndRefusesOneThatNamesNoColumn() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var tools = _services!.GetRequiredService<IMigrationDatabaseTools>();

        // The catalog text of KeyOrderArrayQueries.InArrayAsync, and the same over a column that was renamed.
        var described = (await tools.DescribeStatementsAsync([
            "SELECT id, customer, status, shipped_at, version FROM key_orders WHERE id = ANY(@p0) ORDER BY id",
            "SELECT id FROM key_orders WHERE order_id = ANY(@p0)"
        ], Ct))!;

        described[0].Error.Should().BeNull();
        described[0].Parameters.Should().Equal("_uuid");
        described[0].Columns.Select(static column => column.Name).Should().Equal("id", "customer", "status", "shipped_at", "version");
        described[1].Error.Should().NotBeNull();
    }

    private sealed class Listener(string customer) : ISqlCommandListener {
        public string Text { get; private set; } = "";

        public List<object?> Values { get; } = [];

        public void OnCommand(DbCommand command) {
            if (command.Parameters.Count == 0 || !Equals(command.Parameters[0].Value, customer)) return;

            Text = command.CommandText;
            foreach (DbParameter parameter in command.Parameters) Values.Add(parameter.Value);
        }
    }
}
