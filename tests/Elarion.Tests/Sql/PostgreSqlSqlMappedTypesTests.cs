using System.Net;
using AwesomeAssertions;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;
using Testcontainers.PostgreSql;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>
/// Docker-gated PostgreSQL fixture for the mapped types: creates their tables, a PostgreSQL enum type and the
/// <c>citext</c> extension, then builds the data source the way an application does, with
/// <see cref="SqlPostgreSqlServiceCollectionExtensions.AddElarionPostgreSql(IServiceCollection, string, Action{NpgsqlSlimDataSourceBuilder}, string, long)"/>
/// (after the types exist, so the data source loads them).
/// </summary>
public sealed class PostgreSqlSqlMappedTypesFixture : IAsyncLifetime {
    private PostgreSqlContainer? _container;
    private ServiceProvider? _services;

    public bool IsAvailable { get; private set; }

    public string SkipReason { get; private set; } = "";

    public NpgsqlDataSource DataSource =>
        _services?.GetRequiredService<NpgsqlDataSource>() ?? throw new InvalidOperationException("Fixture unavailable.");

    public async ValueTask InitializeAsync() {
        try {
            var container = await TestContainerLifecycle.Shared.StartAsync(() =>
                new PostgreSqlBuilder("postgres:17-alpine").Build());
            _container = container;
            await using (var setup = NpgsqlDataSource.Create(container.GetConnectionString())) {
                await using var command = setup.CreateCommand(
                    """
                    CREATE EXTENSION IF NOT EXISTS citext;
                    CREATE TYPE typed_mood AS ENUM ('Calm', 'Busy');

                    CREATE TABLE typed_orders (
                        id uuid PRIMARY KEY,
                        customer text NOT NULL,
                        referred_by text NULL,
                        status text NOT NULL,
                        previous_status text NULL,
                        flags int NOT NULL,
                        priority int NOT NULL,
                        escalation text NULL,
                        code text NOT NULL,
                        total_amount numeric NOT NULL,
                        total_currency text NOT NULL,
                        discount_amount numeric NULL,
                        discount_currency text NULL,
                        ship_street text NULL,
                        ship_city text NULL,
                        ship_postcode text NULL,
                        due_on date NOT NULL,
                        delivered_on date NULL,
                        cut_off time NOT NULL,
                        picked_at time NULL,
                        placed_at timestamptz NOT NULL,
                        paid_at timestamptz NULL,
                        note jsonb NULL,
                        version int NOT NULL
                    );

                    CREATE TABLE typed_status_owners (
                        status text PRIMARY KEY,
                        owner uuid NOT NULL
                    );

                    CREATE TABLE typed_postgres_rows (
                        id uuid PRIMARY KEY,
                        tags text[] NOT NULL,
                        scores int[] NULL,
                        statuses text[] NOT NULL,
                        related uuid[] NULL,
                        codes text[] NOT NULL,
                        instants timestamptz[] NOT NULL,
                        mood typed_mood NOT NULL,
                        address inet NULL,
                        network cidr NULL,
                        seats int4range NOT NULL,
                        stay daterange NULL
                    );

                    CREATE TABLE typed_logins (
                        email citext PRIMARY KEY,
                        name text NOT NULL
                    );
                    """);
                await command.ExecuteNonQueryAsync();
            }

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddElarionPostgreSql(container.GetConnectionString());
            _services = services.BuildServiceProvider();
            IsAvailable = true;
        }
        catch (Exception ex) {
            SkipReason = $"PostgreSQL Testcontainer unavailable (Docker required): {ex.Message}";
        }
    }

    public async ValueTask DisposeAsync() {
        if (_services is not null) await _services.DisposeAsync();
        await TestContainerLifecycle.Shared.DisposeAsync(_container);
    }
}

/// <summary>The acceptance scenarios of spec 0017 on PostgreSQL, and those of the types only PostgreSQL has.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlSqlMappedTypesTests(PostgreSqlSqlMappedTypesFixture fixture)
    : SqlMappedTypesTests, IClassFixture<PostgreSqlSqlMappedTypesFixture> {
    protected override bool IsAvailable => fixture.IsAvailable;

    protected override string SkipReason => fixture.SkipReason;

    private protected override SqlSession NewSession() {
        return new SqlSession(new DataSourceSqlDatabase(fixture.DataSource));
    }

    [Fact]
    public async Task QueryValue_OfABigintAsInt_ThrowsNamingBothTypes() {
        // Spec 0048, FR-004: count(*) is a bigint; read as int it fails instead of answering 0.
        Assert.SkipUnless(IsAvailable, SkipReason);
        await using var session = NewSession();

        var read = () => session.QueryValueAsync<int>($"SELECT count(*) FROM typed_orders", Ct);

        (await read.Should().ThrowAsync<InvalidCastException>()).Which.Message.Should().Contain("bigint")
            .And.Contain("System.Int32");
    }

    private static TypedPostgresRow FullRow() {
        return new TypedPostgresRow {
            Id = TypedOrderId.New(),
            Tags = ["red", "large"],
            Scores = [3, 1, 2],
            Statuses = [TypedOrderStatus.Open, TypedOrderStatus.Cancelled],
            Related = [TypedOrderId.New(), TypedOrderId.New()],
            Codes = [new CustomerCode("C-1"), new CustomerCode("C-2")],
            Instants = [new DateTimeOffset(2026, 7, 1, 10, 0, 0, TimeSpan.FromHours(2))],
            Mood = TypedMood.Busy,
            Address = IPAddress.Parse("192.168.1.20"),
            Network = IPNetwork.Parse("10.0.0.0/8"),
            Seats = new NpgsqlRange<int>(1, true, 10, false),
            Stay = new NpgsqlRange<DateOnly>(new DateOnly(2026, 7, 1), true, new DateOnly(2026, 7, 8), false)
        };
    }

    [Fact]
    public async Task InsertAndFind_ArraysNetworkRangesAndAnEnumType_RoundTrip() {
        SkipUnlessAvailable();
        var row = FullRow();
        await using var session = NewSession();
        await session.InsertAsync(row, Ct);

        var found = await session.FindAsync(TypedPostgresRow.ByKey(row.Id), Ct);

        found.Should().BeEquivalentTo(row with {
            Instants = [new DateTimeOffset(2026, 7, 1, 8, 0, 0, TimeSpan.Zero)]
        });
        found!.Scores.Should().BeOfType<List<int>>();
        found.Instants[0].Offset.Should().Be(TimeSpan.Zero);
        (await session.QueryValueAsync<string>($"SELECT mood::text FROM typed_postgres_rows WHERE id = {row.Id}", Ct))
            .Should().Be("Busy");
        (await session.QueryValueAsync<string>(
                $"SELECT statuses[2] FROM typed_postgres_rows WHERE id = {row.Id}", Ct))
            .Should().Be("Cancelled");
    }

    [Fact]
    public async Task CopyIn_ArraysNetworkRangesAnEnumTypeAndNulls_RoundTrip() {
        // Spec 0040, FR-009: each value is written with its column's type, here from the parameter types.
        SkipUnlessAvailable();
        var full = FullRow();
        var sparse = new TypedPostgresRow { Id = TypedOrderId.New(), Tags = [], Seats = NpgsqlRange<int>.Empty };
        await using var session = NewSession();

        (await session.CopyInAsync([full, sparse], Ct)).Should().Be(2);

        (await session.FindAsync(TypedPostgresRow.ByKey(full.Id), Ct)).Should().BeEquivalentTo(full with {
            Instants = [new DateTimeOffset(2026, 7, 1, 8, 0, 0, TimeSpan.Zero)]
        });
        (await session.FindAsync(TypedPostgresRow.ByKey(sparse.Id), Ct)).Should().BeEquivalentTo(sparse);
    }

    [Fact]
    public async Task InsertMany_ARecordWithArrayColumns_SendsABatchOfInserts_AndRoundTrips() {
        // ADR-0179: unnest would take the arrays apart, so the record has no insert over arrays and sends a batch.
        SkipUnlessAvailable();
        GetInsertMany<TypedPostgresRow>().Should().BeNull();
        var full = FullRow();
        var sparse = new TypedPostgresRow { Id = TypedOrderId.New(), Tags = [], Seats = NpgsqlRange<int>.Empty };
        await using var session = NewSession();

        (await session.InsertManyAsync([full, sparse], cancellationToken: Ct)).Should().Be(2);

        (await session.FindAsync(TypedPostgresRow.ByKey(full.Id), Ct)).Should().BeEquivalentTo(full with {
            Instants = [new DateTimeOffset(2026, 7, 1, 8, 0, 0, TimeSpan.Zero)]
        });
        (await session.FindAsync(TypedPostgresRow.ByKey(sparse.Id), Ct)).Should().BeEquivalentTo(sparse);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpsertMany_ArraysNetworkRangesAnEnumTypeAndNulls_RoundTrip(bool stream) {
        // Spec 0140: the record has no insert over arrays, so a list of it is staged as a stream is.
        SkipUnlessAvailable();
        var full = FullRow();
        var sparse = new TypedPostgresRow { Id = TypedOrderId.New(), Tags = [], Seats = NpgsqlRange<int>.Empty };
        await using var session = NewSession();
        await session.InsertAsync(full with { Tags = ["old"], Mood = TypedMood.Calm, Scores = null }, Ct);
        TypedPostgresRow[] rows = [full, sparse];

        (stream ? await session.UpsertManyAsync(rows.ToAsyncEnumerable(), Ct) : await session.UpsertManyAsync(rows, Ct))
            .Should().Be(2);

        (await session.FindAsync(TypedPostgresRow.ByKey(full.Id), Ct)).Should().BeEquivalentTo(full with {
            Instants = [new DateTimeOffset(2026, 7, 1, 8, 0, 0, TimeSpan.Zero)]
        });
        (await session.FindAsync(TypedPostgresRow.ByKey(sparse.Id), Ct)).Should().BeEquivalentTo(sparse);
    }

    private static SqlManyRows<T>? GetInsertMany<T>() where T : ISqlRecord<T> {
        return T.InsertMany;
    }

    [Fact]
    public async Task OverwriteMany_ARecordWithArrayColumns_WritesRowByRow() {
        // Spec 0040, FR-013: unnest would take the arrays apart, so the overwrite sends one update per row.
        SkipUnlessAvailable();
        var first = FullRow();
        var second = FullRow();
        await using var session = NewSession();
        await session.CopyInAsync([first, second], Ct);

        var written = await session.OverwriteManyAsync([first with { Tags = ["changed"] }, second with { Scores = null }], Ct);

        written.Should().Be(2);
        (await session.FindAsync(TypedPostgresRow.ByKey(first.Id), Ct))!.Tags.Should().Equal("changed");
        (await session.FindAsync(TypedPostgresRow.ByKey(second.Id), Ct))!.Scores.Should().BeNull();
    }

    [Fact]
    public async Task InsertAndFind_NullAndEmptyArraysAndNullProviderTypes_RoundTrip() {
        SkipUnlessAvailable();
        var row = new TypedPostgresRow {
            Id = TypedOrderId.New(),
            Tags = [],
            Seats = NpgsqlRange<int>.Empty
        };
        await using var session = NewSession();
        await session.InsertAsync(row, Ct);

        var found = await session.FindAsync(TypedPostgresRow.ByKey(row.Id), Ct);

        found.Should().BeEquivalentTo(row);
        found!.Scores.Should().BeNull();
        found.Related.Should().BeNull();
        found.Address.Should().BeNull();
        found.Stay.Should().BeNull();
    }

    [Fact]
    public async Task UpdateByKey_AssignsArraysAndProviderTypes() {
        SkipUnlessAvailable();
        var row = FullRow();
        await using var session = NewSession();
        await session.InsertAsync(row, Ct);

        var updated = await session.UpdateAsync(
            TypedPostgresRow.ByKey(row.Id),
            TypedPostgresRow.Set.Tags(["blue"]),
            TypedPostgresRow.Set.Statuses([TypedOrderStatus.Shipped]),
            TypedPostgresRow.Set.Related(null),
            TypedPostgresRow.Set.Mood(TypedMood.Calm),
            TypedPostgresRow.Set.Address(IPAddress.IPv6Loopback),
            TypedPostgresRow.Set.Seats(new NpgsqlRange<int>(5, true, 6, false)));

        updated.Should().BeTrue();
        (await session.FindAsync(TypedPostgresRow.ByKey(row.Id), Ct)).Should().BeEquivalentTo(row with {
            Tags = ["blue"],
            Statuses = [TypedOrderStatus.Shipped],
            Related = null,
            Mood = TypedMood.Calm,
            Address = IPAddress.IPv6Loopback,
            Seats = new NpgsqlRange<int>(5, true, 6, false),
            Instants = [new DateTimeOffset(2026, 7, 1, 8, 0, 0, TimeSpan.Zero)]
        });
    }

    [Fact]
    public async Task KeyStatements_CitextKey_FindByKeyIgnoresCase() {
        SkipUnlessAvailable();
        var email = "Ada" + Guid.CreateVersion7().ToString("N")[..8] + "@Example.com";
        await using var session = NewSession();
        var login = await session.InsertAsync(new TypedLogin { Email = email, Name = "Ada" }, Ct);

        var found = await session.FindAsync(TypedLogin.ByKey(email.ToUpperInvariant()), Ct);
        var deleted = await session.DeleteAsync(TypedLogin.ByKey(email.ToLowerInvariant()), Ct);

        found.Should().Be(login);
        deleted.Should().BeTrue();
    }

    [Fact]
    public async Task HandWrittenStatement_ArrayOfTypedIdsAndEnums_BindsTheirValues() {
        SkipUnlessAvailable();
        await using var session = NewSession();
        var first = await session.InsertAsync(FullRow(), Ct);
        var second = await session.InsertAsync(FullRow() with { Mood = TypedMood.Calm }, Ct);
        await session.InsertAsync(FullRow(), Ct);
        TypedOrderId[] ids = [first.Id, second.Id];

        var found = await session.QueryAsync<TypedPostgresRow>(
            $"""
             SELECT * FROM typed_postgres_rows
             WHERE id = ANY({SqlArray.Of(ids)})
               AND statuses && {SqlArray.Of(new[] { TypedOrderStatus.Cancelled })}
               AND address = {IPAddress.Parse("192.168.1.20")}
               AND seats @> {4}
             """, Ct);

        found.Select(static row => row.Id).Should().BeEquivalentTo(ids);
    }
}
