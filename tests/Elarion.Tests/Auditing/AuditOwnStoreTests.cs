using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Jobs;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Stores;
using Elarion.Auditing.PostgreSql;
using Elarion.Auditing.PostgreSql.Operations;
using Elarion.Devices;
using Elarion.Devices.Operations;
using Elarion.Jobs;
using Elarion.Jobs.Operations;
using Elarion.Migrations;
using Elarion.Sql.PostgreSql;
using Elarion.Sql.Tenancy;
using Elarion.Tests.Authorization;
using Elarion.Tests.Devices;
using Elarion.Tests.Jobs;
using Elarion.Tests.Migrations;
using Elarion.Tests.SqlTenancy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Elarion.Tests.Auditing;

/// <summary>
/// The audit trail of calls in no tenant under a store per tenant (spec 0164, FR-002): they are recorded in the
/// application's own store, with the framework's own operator modules as the callers.
/// </summary>
[Trait("Category", "Integration")]
public sealed class AuditOwnStoreTests(PostgreSqlMigrationsFixture fixture) : IClassFixture<PostgreSqlMigrationsFixture> {
    // Who runs the whole application, and so works in its own store (ADR-0327).
    private const string Application = "application";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<(TenantHost Host, string Catalog)> HostAsync(bool trail = true, Action<IServiceCollection>? more = null) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var catalog = await fixture.CreateDatabaseAsync(Ct);
        var host = TenantHost.Create(services => {
            services.AddLogging();
            services.AddElarionTenantStores(PostgreSqlTenantStores.On(catalog));
            services.AddElarionPostgreSqlDevices();
            services.AddElarionQueues(configure: static options => options.RunWorker = false).AddElarionJobs();
            DeviceKindsUnderTest.Add(services);
            DevicesModuleElarionModuleServices.ConfigureDefaultServices(services);
            JobsModuleElarionModuleServices.ConfigureDefaultServices(services);
            if (trail) AuditTrailModuleElarionModuleServices.ConfigureDefaultServices(services);
            services.AddElarionAuthorization(static options =>
                options.GrantAllToAuthenticated().Grant(Application, TenancyPermissions.WholeApplication));
            services.AddScoped<ICurrentUser>(static provider => new FakeCurrentUser {
                UserId = "op-1", IsAuthenticated = true, Roles = [Application], Grants = provider.GetRequiredService<IPermissionGrants>()
            });
            if (trail) services.AddElarionPostgreSqlAuditing();
            more?.Invoke(services);
        });
        await host.MigrateAsync(Ct);
        await host.Stores.ProvisionAsync("north", cancellationToken: Ct);
        return (host, catalog);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Spec0164_FR002_ACallInNoTenant_IsRecordedInTheApplicationsOwnStore(bool ownStore) {
        var (host, catalog) = await HostAsync();
        await using var _1 = host;

        // The application's own store, also where it was entered from a tenant.
        await PauseAsync(host, ownStore ? "north" : null, ownStore);

        (await RecordsAsync(catalog, "elarion_catalog_audit_log")).Should().Equal("jobs.queues.pause mails Succeeded op-1 -");
        (await RecordsAsync(TenantOf(catalog), "elarion_audit_log")).Should().BeEmpty();
        (await TablesAsync(TenantOf(catalog))).Should().Contain("elarion_audit_log").And.NotContain("elarion_catalog_audit_log");
        (await TablesAsync(catalog)).Should().Contain("elarion_catalog_audit_log").And.NotContain("elarion_audit_log");
    }

    [Fact]
    public async Task Spec0164_FR002_ACallInATenant_IsRecordedInThatTenantsStore() {
        var (host, catalog) = await HostAsync();
        await using var _1 = host;

        var created = await CallAsync<CreateDevice, Device>(host, "north", new CreateDevice { Kind = "own-store", Name = "North 3" });

        (await RecordsAsync(TenantOf(catalog), "elarion_audit_log"))
            .Should().Equal($"devices.create {created.Value.Id} Succeeded op-1 -");
        (await RecordsAsync(catalog, "elarion_catalog_audit_log")).Should().BeEmpty();
    }

    [Fact]
    public async Task Spec0164_FR002_AFailedCallInNoTenant_IsRecordedToo() {
        var (host, catalog) = await HostAsync();
        await using var _1 = host;

        (await CallAsync<PauseQueue, QueueInfo>(host, null, new PauseQueue { Name = "" })).IsSuccess.Should().BeFalse();

        (await RecordsAsync(catalog, "elarion_catalog_audit_log")).Should().Equal("jobs.queues.pause Failed op-1 -");
    }

    [Theory]
    [InlineData("ghost", true)]
    [InlineData("ghost", false)]
    [InlineData("north", true)]
    [InlineData("north", false)]
    public async Task Spec0164_FR002_ACallInATenantWhoseStoreIsRefused_IsRecordedInTheApplicationsOwnStore(string tenant, bool permitted) {
        var (host, catalog) = await HostAsync(more: services => {
            if (!permitted) services.AddSingleton<IPermissionGrants>(PermissionGrants.None);
        });
        await using var _1 = host;
        // A tenant nobody provisioned, as a made-up name in an address, and one that is suspended.
        await host.Stores.SuspendAsync("north", Ct);

        if (permitted)
            await FluentActions.Awaiting(CreateAsync).Should().ThrowAsync<TenantStoreUnavailableException>();
        else
            (await CreateAsync()).Error.Kind.Should().Be(ErrorKind.Forbidden);

        (await RecordsAsync(catalog, "elarion_catalog_audit_log")).Should()
            .Equal($"devices.create {(permitted ? "Failed" : "Denied")} op-1 {tenant}");
        (await RecordsAsync(TenantOf(catalog), "elarion_audit_log")).Should().BeEmpty();

        // The way in, which asks who may call.
        async Task<Result<Device>> CreateAsync() {
            await using var scope = host.Enter(tenant);
            return await scope.ServiceProvider.GetRequiredService<IOperation<CreateDevice, Result<Device>>>()
                .HandleAsync(new CreateDevice { Kind = "own-store", Name = "Hall 3" }, Ct);
        }
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, "north")]
    public async Task Spec0164_FR002_AScopeOnTheApplicationsOwnStore_RecordsInItsTransaction(bool failCommit, string? entered) {
        // What a job of the whole application runs in: its unit of work is on that store, whatever tenant the job enters.
        var (host, catalog) = await HostAsync();
        await using var _1 = host;
        await using var scope = host.Services.GetRequiredService<IStoreLoop>().OwnStore.CreateAsyncScope();
        using var _2 = entered is null ? null : scope.ServiceProvider.GetRequiredService<ITenantContext>().Scope(entered);

        var run = () => AuditPipeline.RunAsync(scope.ServiceProvider, async (audit, ct) => {
            audit.SetResourceId("r-1");
            (await RecordsAsync(catalog, "elarion_catalog_audit_log")).Should().BeEmpty();
            return Result<string>.Success("ok");
        }, Ct, failCommit);

        if (failCommit) await run.Should().ThrowAsync<InvalidOperationException>();
        else await run();
        (await RecordsAsync(catalog, "elarion_catalog_audit_log")).Should()
            .Equal($"{AuditPipeline.Action} r-1 {(failCommit ? "Failed" : "Succeeded")} - {entered ?? "-"}");
    }

    [Fact]
    public async Task Adr0327_TheTenantOfAnEarlierRefusedCall_BecomesADetail() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var catalog = await fixture.CreateDatabaseAsync(Ct);
        await MigrateAsync(withoutTenant: false);
        await ExecuteAsync(catalog,
            """
            INSERT INTO elarion_catalog_audit_log (id, occurred_at_utc, action, outcome, tenant_id, details) VALUES
                (gen_random_uuid(), '2026-12-29T08:00Z', 'a', 'Failed', 'ghost', NULL),
                (gen_random_uuid(), '2026-12-29T09:00Z', 'b', 'Failed', 'no"rth', '{"note":"x\u0000y"}'),
                (gen_random_uuid(), '2026-12-29T10:00Z', 'c', 'Succeeded', NULL, '{"note":"z"}');
            """);

        await MigrateAsync(withoutTenant: true);

        (await ReadAsync(catalog, "SELECT coalesce(details, '-') FROM elarion_catalog_audit_log ORDER BY occurred_at_utc")).Should()
            .Equal("""{"tenant":"ghost"}""", """{"tenant":"no\"rth","note":"x\u0000y"}""", """{"note":"z"}""");
        (await ReadAsync(catalog, "SELECT column_name FROM information_schema.columns WHERE table_name = 'elarion_catalog_audit_log'"))
            .Should().NotContain("tenant_id");

        async Task MigrateAsync(bool withoutTenant) {
            await using var host = TenantHost.Create(services => {
                services.AddLogging();
                services.AddElarionTenantStores(PostgreSqlTenantStores.On(catalog));
                services.AddElarionPostgreSqlAuditing();
                if (withoutTenant) return;
                foreach (var step in services.Where(static service => service.ServiceType == typeof(ICodeMigration)
                                                                      && service.ImplementationType?.Name.Contains("WithoutTenant") == true).ToArray())
                    services.Remove(step);
            });
            await host.MigrateAsync(Ct);
        }
    }

    [Fact]
    public async Task Spec0164_FR022_FR023_ACallerReadsTheTrailOfTheStoreTheyAreIn() {
        var (host, catalog) = await HostAsync();
        await using var _1 = host;
        await PauseAsync(host, null);
        await CallAsync<CreateDevice, Device>(host, "north", new CreateDevice { Kind = "own-store", Name = "B" });

        var own = (await CallAsync<ListAuditTrail, AuditTrailPage>(host, null, new ListAuditTrail())).Value;
        var fromATenant = (await CallAsync<ListAuditTrail, AuditTrailPage>(host, "north", new ListAuditTrail(), true)).Value;
        var north = (await CallAsync<ListAuditTrail, AuditTrailPage>(host, "north", new ListAuditTrail())).Value;

        own.Items.Should().ContainSingle();
        fromATenant.Items.Should().Equal(own.Items);
        north.Items.Should().ContainSingle().Which.Id.Should().NotBe(own.Items[0].Id);
        (await CallAsync<GetAuditEntry, AuditTrailEntry>(host, null, new GetAuditEntry { Id = north.Items[0].Id })).IsSuccess.Should().BeFalse();
        (await CallAsync<GetAuditEntry, AuditTrailEntry>(host, "north", new GetAuditEntry { Id = north.Items[0].Id })).IsSuccess.Should().BeTrue();
        (await CallAsync<GetAuditTrailStatus, AuditTrailStatus>(host, "north", new GetAuditTrailStatus())).Value.Extent!.OldestAt
            .Should().NotBeNull("the tenant's own store is the whole of its trail");
    }

    [Fact]
    public async Task Spec0164_FR023_ACallerInNoTenant_WhoDoesNotWorkForTheWholeApplication_ReadsNoTrail() {
        var (host, _) = await HostAsync(true, static services => services.AddScoped<ICurrentUser>(static provider => new FakeCurrentUser {
            UserId = "admin-1", IsAuthenticated = true, Grants = provider.GetRequiredService<IPermissionGrants>()
        }));
        await using var _1 = host;

        (await CallAsync<ListAuditTrail, AuditTrailPage>(host, null, new ListAuditTrail())).Error.Code
            .Should().Be(AuditTrailErrors.StoreRequired);
        (await CallAsync<ListAuditTrail, AuditTrailPage>(host, "north", new ListAuditTrail())).IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task Spec0164_FR002_RetentionAndSealing_RunInTheApplicationsOwnStoreToo() {
        var (host, catalog) = await HostAsync(true, static services => {
            services.AddElarionAuditSealing(static seals => {
                seals.SignWith("k", [.. Enumerable.Repeat((byte)7, 32)]);
                seals.Interval = TimeSpan.FromMilliseconds(100);
            });
        });
        await using var _1 = host;
        await PauseAsync(host, null);
        await CallAsync<CreateDevice, Device>(host, "north", new CreateDevice { Kind = "own-store", Name = "B" });

        var worker = host.Services.GetServices<IHostedService>().OfType<AuditSealService>().Single();
        await worker.StartAsync(Ct);
        await Wait.UntilAsync(async () => (await VerifyAsync(host, null)).Seals == 1 && (await VerifyAsync(host, "north")).Seals == 1);
        await worker.StopAsync(Ct);

        var own = await VerifyAsync(host, null);
        own.Intact.Should().BeTrue(own.Finding);
        own.SealedRecords.Should().Be(1);

        // Every record is older than the window: the purge takes both stores' and says so in each chain.
        var retention = new AuditRetentionService(host.Services.GetRequiredService<IServiceScopeFactory>(),
            new AuditRetentionOptions { RetainFor = TimeSpan.FromTicks(1), PollingInterval = TimeSpan.FromHours(1) }, TimeProvider.System,
            NullLogger<AuditRetentionService>.Instance, host.Services.GetRequiredService<IStoreLoop>(),
            host.Services.GetRequiredService<AuditSealer>(), host.Services.GetRequiredService<AuditOwnStoreTables>());
        await retention.StartAsync(Ct);
        await Wait.UntilAsync(async () => (await RecordsAsync(catalog, "elarion_catalog_audit_log")).Count == 0
                                          && (await RecordsAsync(TenantOf(catalog), "elarion_audit_log")).Count == 0);
        await retention.StopAsync(Ct);
        (await VerifyAsync(host, null)).Intact.Should().BeTrue();

        // A change there is found there.
        await PauseAsync(host, null);
        await host.Services.GetRequiredService<AuditSealer>()
            .SealAsync(host.Services.GetRequiredService<IStoreLoop>().OwnStore, Ct);
        await ExecuteAsync(catalog, "UPDATE elarion_catalog_audit_log SET user_id = 'somebody'");
        (await VerifyAsync(host, null)).Intact.Should().BeFalse();
        (await VerifyAsync(host, "north")).Intact.Should().BeTrue();
    }

    [Fact]
    public async Task Spec0164_FR002_RetentionWithoutSealing_PurgesTheApplicationsOwnStore() {
        var (host, catalog) = await HostAsync();
        await using var _1 = host;
        await PauseAsync(host, null);
        var retention = new AuditRetentionService(host.Services.GetRequiredService<IServiceScopeFactory>(),
            new AuditRetentionOptions { RetainFor = TimeSpan.FromTicks(1), PollingInterval = TimeSpan.FromHours(1) }, TimeProvider.System,
            NullLogger<AuditRetentionService>.Instance, host.Services.GetRequiredService<IStoreLoop>(), null,
            host.Services.GetRequiredService<AuditOwnStoreTables>());

        await retention.StartAsync(Ct);
        await Wait.UntilAsync(async () => (await RecordsAsync(catalog, "elarion_catalog_audit_log")).Count == 0);
        await retention.StopAsync(Ct);
    }

    [Fact]
    public void Spec0164_FR002_ATrailAndItsSealingRegisteredBeforeTheStores_GetTheTablesWithTheNextCall() {
        // The documented way to set retention and sealing is before AddElarion, which names the stores and calls again.
        var services = new ServiceCollection();
        services.AddElarionAuditSealing(static seals => seals.SignWith("k", new byte[32]));
        services.AddElarionPostgreSqlAuditing(static options => options.RetainFor = TimeSpan.FromDays(30));
        services.AddElarionTenantStores(PostgreSqlTenantStores.On("Host=localhost;Database=none"));
        CatalogStreams(services).Should().BeEmpty();

        services.AddElarionPostgreSqlAuditing();
        services.AddElarionPostgreSqlAuditing();

        CatalogStreams(services).Should().Equal("Elarion.Auditing.Catalog", "Elarion.Auditing.Sealing.Catalog");
        services.Should().ContainSingle(static d => d.ServiceType == typeof(AuditOwnStoreTables));
        services.Select(static d => d.ImplementationInstance).OfType<AuditRetentionOptions>()
            .Should().ContainSingle().Which.RetainFor.Should().Be(TimeSpan.FromDays(30));

        static IEnumerable<string> CatalogStreams(IServiceCollection services) {
            return services.Select(static d => d.ImplementationInstance).OfType<MigrationStream>()
                .Select(static stream => stream.Name).Where(static name => name.StartsWith("Elarion.Auditing", StringComparison.Ordinal)
                    && name.EndsWith("Catalog", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task Spec0164_FR002_ATrailRegisteredBeforeTheStoresOnly_RefusesACallInNoTenant_SayingWhy() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var catalog = await fixture.CreateDatabaseAsync(Ct);
        await using var host = TenantHost.Create(services => {
            services.AddLogging();
            services.AddElarionPostgreSqlAuditing();
            services.AddElarionTenantStores(PostgreSqlTenantStores.On(catalog));
        });
        await host.MigrateAsync(Ct);
        await using var scope = host.Enter(null);

        var run = () => AuditPipeline.RunAsync(scope.ServiceProvider,
            static (_, _) => Task.FromResult(Result<string>.Success("ok")), Ct);

        (await run.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Be(AuditStores.OwnTablesMissing);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Spec0164_FR002_JobsAreRetriedInNoTenant(bool trail) {
        var (host, _) = await HostAsync(trail);
        await using var _1 = host;

        var retried = await CallAsync<RetryJobs, RetriedJobs>(host, null,
            new RetryJobs { Filter = new JobFilter { Name = "test.none" } });

        retried.IsSuccess.Should().BeTrue(retried.IsSuccess ? null : retried.Error.Message);
    }

    // An operation that works in the application's own store as in a tenant's.
    private static async Task PauseAsync(TenantHost host, string? tenant, bool ownStore = false) {
        var paused = await CallAsync<PauseQueue, QueueInfo>(host, tenant, new PauseQueue { Name = "mails" }, ownStore);
        paused.IsSuccess.Should().BeTrue(paused.IsSuccess ? null : paused.Error.Message);
    }

    private static async Task<AuditTrailVerification> VerifyAsync(TenantHost host, string? tenant) {
        await using var scope = host.Enter(tenant);
        return await scope.ServiceProvider.GetRequiredService<IAuditTrailVerifier>().VerifyAsync(Ct);
    }

    private static string TenantOf(string catalog) {
        var builder = new NpgsqlConnectionStringBuilder(catalog);
        builder.Database += "_north";
        return builder.ConnectionString;
    }

    private static Task<List<string>> TablesAsync(string database) {
        return ReadAsync(database, "SELECT table_name FROM information_schema.tables WHERE table_schema = 'public'");
    }

    private static Task<List<string>> RecordsAsync(string database, string table) {
        return ReadAsync(database,
            "SELECT concat_ws(' ', action, resource_id, outcome, coalesce(user_id, '-'), coalesce(details::json ->> 'tenant', '-')) "
            + $"FROM {table} ORDER BY occurred_at_utc, id");
    }

    private static async Task<List<string>> ReadAsync(string database, string sql) {
        await using var connection = new NpgsqlConnection(database);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var values = new List<string>();
        while (await reader.ReadAsync(Ct)) values.Add(reader.GetString(0));
        return values;
    }

    private static async Task ExecuteAsync(string database, string sql) {
        await using var connection = new NpgsqlConnection(database);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task<Result<TResponse>> CallAsync<TRequest, TResponse>(TenantHost host, string? tenant, TRequest request,
        bool ownStore = false) {
        await using var scope = host.Enter(tenant);
        using var _ = ownStore ? scope.ServiceProvider.GetRequiredService<ITenantContext>().OwnStore() : null;
        return await scope.ServiceProvider.GetRequiredService<IHandler<TRequest, Result<TResponse>>>().HandleAsync(request, Ct);
    }
}
