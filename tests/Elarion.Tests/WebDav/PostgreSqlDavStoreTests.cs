using System.Text;
using AwesomeAssertions;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Pipeline;
using Elarion.EntityFrameworkCore.UnitOfWork;
using Elarion.Sql.PostgreSql;
using Elarion.Tests.Infrastructure;
using Elarion.WebDav;
using Elarion.WebDav.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Elarion.Tests.WebDav;

/// <summary>
/// The DAV store on PostgreSQL (ADR-0145): per <see cref="StoreHost"/> a database whose tables the store's migration
/// stream created. <see cref="CreateServicesAsync"/> builds a provider of its own on it, as one node of an application
/// does: the database registered for the SQL session, an EF Core context enlisted in it for
/// <see cref="StoreHost.EntityFrameworkCore"/>, the store, the test protocol and a scoped test user.
/// </summary>
public sealed class PostgreSqlDavStoreFixture : PostgreSqlStoreFixture {
    protected override void AddStore(IServiceCollection services) {
        services.AddElarionPostgreSqlWebDav();
        AddTestProtocol(services);
    }

    /// <summary>A node of <paramref name="kind"/>'s deployment, on its migrated database.</summary>
    public async Task<ServiceProvider> CreateServicesAsync(StoreHost kind, TimeProvider time,
        Action<WebDavOptions>? options = null, Action<IServiceCollection>? configure = null) {
        var connectionString = await ConnectionStringAsync(kind);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(time);
        AddDatabase(services, kind, connectionString);
        services.AddElarionPostgreSqlWebDav(configure: options);
        AddTestProtocol(services);
        configure?.Invoke(services);
        return services.BuildServiceProvider();
    }

    /// <summary>The connection string of <paramref name="kind"/>'s migrated database.</summary>
    public async Task<string> ConnectionStringAsync(StoreHost kind) => (await GetHostAsync(kind)).ConnectionString;

    /// <summary>Registers the database for the SQL session, with the EF Core context enlisted in it for an EF host.</summary>
    public static void AddDatabase(IServiceCollection services, StoreHost kind, string connectionString) {
        services.AddLogging();
        services.AddElarionPostgreSql(connectionString);
        if (kind is StoreHost.EntityFrameworkCore)
            services.AddElarionDbContext<StoreHostDbContext>((options, connection) => options.UseNpgsql(connection));
    }

    private static void AddTestProtocol(IServiceCollection services) {
        services.AddSingleton<IDavProtocol, TestThingsProtocol>();
        services.AddScoped<TestUserAccessor>();
        services.AddScoped<ICurrentUser>(p => p.GetRequiredService<TestUserAccessor>().User);
    }
}

/// <summary>The store contract on the PostgreSQL store, in a host with EF Core enlisted in the SQL session.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlDavStoreContractTestsOnEfHost(PostgreSqlDavStoreFixture fixture)
    : DavStoreContractTests, IClassFixture<PostgreSqlDavStoreFixture> {
    protected override Task<ServiceProvider> CreateServicesAsync(FakeTimeProvider time, Action<WebDavOptions>? options = null) =>
        fixture.CreateServicesAsync(StoreHost.EntityFrameworkCore, time, options);

    protected override void SkipUnlessAvailable() => Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
}

/// <summary>The store contract on the PostgreSQL store, in a host on the SQL session alone.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlDavStoreContractTestsOnSqlHost(PostgreSqlDavStoreFixture fixture)
    : DavStoreContractTests, IClassFixture<PostgreSqlDavStoreFixture> {
    protected override Task<ServiceProvider> CreateServicesAsync(FakeTimeProvider time, Action<WebDavOptions>? options = null) =>
        fixture.CreateServicesAsync(StoreHost.Sql, time, options);

    protected override void SkipUnlessAvailable() => Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
}

/// <summary>What only a real database shows: the unit of work, row locks and the published table names.</summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlDavStoreTests(PostgreSqlDavStoreFixture fixture) : IClassFixture<PostgreSqlDavStoreFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<StoreHost> Hosts => [StoreHost.EntityFrameworkCore, StoreHost.Sql];

    private static DavObjectContent Content(string uid, string text) {
        var bytes = Encoding.UTF8.GetBytes(text);
        return new DavObjectContent { Name = uid + ".ics", Uid = uid, Content = bytes, ContentType = "text/plain", ETag = DavETag.Compute(bytes) };
    }

    [Theory]
    [MemberData(nameof(Hosts))]
    public async Task APublishInTheHandlersUnitOfWork_CommitsWithTheBusinessRow_AndLeavesNothingWhenItRollsBack(StoreHost kind) {
        await using var services = await fixture.CreateServicesAsync(kind, TimeProvider.System);
        var host = await fixture.GetHostAsync(kind);
        var address = new DavCollectionAddress("thing", "tx" + Guid.NewGuid().ToString("N")[..8], "k");
        var rolledBack = "dav-rb-" + Guid.NewGuid().ToString("N");
        var committed = "dav-ok-" + Guid.NewGuid().ToString("N");

        await using (var scope = new StoreTestScope(kind, services.CreateAsyncScope())) {
            await using var unitOfWork = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            await scope.WriteBusinessRowAsync(rolledBack, Ct);
            await scope.Get<IDavCollectionStore>().PublishAsync(address, Content("a", "A"), Ct);
            await using (var outside = services.CreateAsyncScope())
                (await outside.ServiceProvider.GetRequiredService<IDavCollectionStore>().GetStatesAsync([address], Ct))[0].SyncSeq
                    .Should().Be(0, "an uncommitted publish is invisible to other connections");
            await unitOfWork.RollbackAsync(Ct);
        }

        (await host.CountBusinessRowsAsync(rolledBack)).Should().Be(0);
        (await host.ScalarAsync<long>("SELECT count(*) FROM elarion_dav_changes WHERE collection_id = $1", address.Id)).Should().Be(0);
        (await host.ScalarAsync<long>("SELECT count(*) FROM elarion_dav_objects WHERE collection_id = $1", address.Id)).Should().Be(0);

        await using (var scope = new StoreTestScope(kind, services.CreateAsyncScope())) {
            await using var unitOfWork = await scope.UnitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            await scope.WriteBusinessRowAsync(committed, Ct);
            await scope.Get<IDavCollectionStore>().PublishAsync(address, Content("a", "A"), Ct);
            await unitOfWork.CommitAsync(Ct);
        }

        (await host.CountBusinessRowsAsync(committed)).Should().Be(1);
        await using (var scope = services.CreateAsyncScope())
            (await scope.ServiceProvider.GetRequiredService<IDavCollectionStore>().GetStatesAsync([address], Ct))[0].SyncSeq.Should().Be(1);
    }

    [Theory]
    [MemberData(nameof(Hosts))]
    public async Task APublishOutsideAUnitOfWork_CommitsOnItsOwn(StoreHost kind) {
        await using var services = await fixture.CreateServicesAsync(kind, TimeProvider.System);
        var address = new DavCollectionAddress("thing", "own" + Guid.NewGuid().ToString("N")[..8], "k");

        await using (var scope = services.CreateAsyncScope()) {
            var store = scope.ServiceProvider.GetRequiredService<IDavCollectionStore>();
            (await store.PublishAsync(address, Content("a", "A"), Ct)).Should().Be(DavPublishOutcome.Added);
            scope.ServiceProvider.GetRequiredService<Elarion.Sql.ISqlSession>().CurrentTransaction.Should().BeNull();
        }

        await using (var other = services.CreateAsyncScope())
            (await other.ServiceProvider.GetRequiredService<IDavCollectionStore>().GetStatesAsync([address], Ct))[0].SyncSeq.Should().Be(1);
    }

    [Theory]
    [MemberData(nameof(Hosts))]
    public async Task TwoPublishersOfOneCalendarInParallelUnitsOfWork_GetStrictlyIncreasingTokensAndLoseNoChange(StoreHost kind) {
        await using var services = await fixture.CreateServicesAsync(kind, TimeProvider.System);
        var address = new DavCollectionAddress("thing", "par" + Guid.NewGuid().ToString("N")[..8], "k");
        const int perWriter = 25;

        async Task WriterAsync(string prefix) {
            for (var i = 0; i < perWriter; i++) {
                await using var scope = services.CreateAsyncScope();
                await using var unitOfWork = await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, Ct);
                await scope.ServiceProvider.GetRequiredService<IDavCollectionStore>().PublishAsync(address, Content(prefix + i, "x"), Ct);
                await unitOfWork.CommitAsync(Ct);
            }
        }

        await Task.WhenAll(Task.Run(() => WriterAsync("a"), Ct), Task.Run(() => WriterAsync("b"), Ct));

        await using var check = services.CreateAsyncScope();
        var store = check.ServiceProvider.GetRequiredService<IDavCollectionStore>();
        var changes = await store.GetChangesAsync(address.Id, 0, Ct);
        changes!.CurrentSeq.Should().Be(2 * perWriter);
        changes.Changes.Select(static c => c.Seq).Should().Equal(Enumerable.Range(1, 2 * perWriter).Select(static i => (long)i));
        changes.Changes.Select(static c => c.Name).Distinct().Should().HaveCount(2 * perWriter);
        (await store.ListMembersAsync(address.Id, Ct).CountAsync(Ct)).Should().Be(2 * perWriter);
    }

    [Theory]
    [MemberData(nameof(Hosts))]
    public async Task SyncingAnUnchangedCalendar_WritesNothing(StoreHost kind) {
        await using var services = await fixture.CreateServicesAsync(kind, TimeProvider.System);
        var host = await fixture.GetHostAsync(kind);
        var address = new DavCollectionAddress("thing", "ro" + Guid.NewGuid().ToString("N")[..8], "k");
        var protocol = (TestThingsProtocol)services.GetRequiredService<IDavProtocol>();
        protocol.Show("u1", address.Source, address.Key);
        await using (var scope = services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<IDavCollectionStore>().PublishAsync(address, Content("a", "A"), Ct);
        var before = await WritesAsync();

        var dispatcher = services.GetRequiredService<DavDispatcher>();
        for (var i = 0; i < 20; i++) {
            await using var scope = services.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<TestUserAccessor>().User = new TestDavUser("u1");
            var token = DavSyncToken.Format(address.Id, 1);
            var response = await dispatcher.HandleAsync(new DavRequest {
                Method = "REPORT", Path = "/things/u1/" + address.Segment + "/", HrefBase = "/dav",
                Body = new MemoryStream(Encoding.UTF8.GetBytes(DavTestHarness.SyncCollection(token))),
            }, scope.ServiceProvider, Ct);
            await response.WriteBodyAsync(Stream.Null, Ct);
            response.StatusCode.Should().Be(207);
        }

        (await WritesAsync()).Should().Be(before);

        // Row versions (xmin) change with every write; the journal only grows by inserts.
        async Task<string> WritesAsync() {
            var versions = await host.ScalarAsync<string>(
                "SELECT string_agg(xmin::text, ',') FROM (SELECT xmin FROM elarion_dav_collections WHERE id = $1 "
                + "UNION ALL SELECT xmin FROM elarion_dav_objects WHERE collection_id = $1) v", address.Id);
            var journal = await host.ScalarAsync<long>("SELECT count(*) FROM elarion_dav_changes WHERE collection_id = $1", address.Id);
            return versions + "|" + journal;
        }
    }

    [Fact]
    public async Task TheTables_HaveThePublishedNamesAndKeys() {
        var host = await fixture.GetHostAsync(StoreHost.Sql);

        var tables = await host.ScalarAsync<string>(
            "SELECT string_agg(table_name::text, ',' ORDER BY table_name) FROM information_schema.tables WHERE table_name LIKE 'elarion_dav_%'");
        var objectColumns = await host.ScalarAsync<string>(
            "SELECT string_agg(column_name::text, ',' ORDER BY column_name) FROM information_schema.columns WHERE table_name = 'elarion_dav_objects'");
        var uniqueIndexes = await host.ScalarAsync<string>(
            "SELECT string_agg(indexdef, '|') FROM pg_indexes WHERE tablename LIKE 'elarion_dav_%' AND indexdef LIKE 'CREATE UNIQUE INDEX%'");

        tables.Should().Be("elarion_dav_changes,elarion_dav_collections,elarion_dav_objects");
        objectColumns.Should().Be("collection_id,content,content_type,etag,name,range_end,range_start,size,uid");
        uniqueIndexes.Should().Contain("(kind, source, key)").And.Contain("(collection_id, uid)");
    }
}
