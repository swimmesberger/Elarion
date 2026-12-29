using System.Security.Claims;
using Elarion.Journals;
using Elarion.Migrations;
using Elarion.Sql.Tenancy;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Testing.Sql;

/// <summary>
/// The test fixture of an application with a store per tenant (ADR-0166): the leased database is the tenant catalog,
/// the fixture declares its tenants, and every test starts with those tenants active, each with a store of its own that
/// holds what the plan and its required data put there. The tenants' stores live beside the catalog and go with it: a
/// database <c>{catalog}_{tenant}</c> on the PostgreSQL test server, files in
/// <see cref="ElarionTestDatabase.TenantDirectory"/> on SQLite. The pool, the reuse of migrated databases and the two
/// clean states are <see cref="ElarionTestFixture"/>'s.
/// </summary>
/// <remarks>
/// <para>
/// Start the host with a store per tenant over the leased database: <c>AddElarionPostgreSqlTenantStores</c> with
/// <see cref="ElarionTestDatabase.ConnectionString"/>, or <c>AddElarionSqliteTenantStores</c> with it and
/// <see cref="ElarionTestDatabase.TenantDirectory"/>. The fixture provisions the declared tenants after the plan ran.
/// </para>
/// <para>
/// A test scope (<see cref="BeginScopeAsync(string, ClaimsPrincipal, CancellationToken)"/>) is inside one tenant and
/// rolls back; <see cref="RunInScopeAsync(string, Func{IServiceProvider, CancellationToken, Task}, ClaimsPrincipal, CancellationToken)"/>
/// commits. A reset, before a test that commits or after one, empties the catalog but for its tenants, drops and forgets
/// every tenant a test provisioned so that its id can be provisioned again, activates a declared tenant a test
/// suspended, and empties each declared tenant's store and writes its required data again.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// public sealed class WorkspacesHost() : TenantStoreTestFixture(SqliteTestServer.Default, "acme", "globex"), IAsyncLifetime {
///     private WebApplicationFactory&lt;Program&gt;? _factory;
///
///     protected override ValueTask&lt;IServiceProvider&gt; StartHostAsync(ElarionTestDatabase database, CancellationToken ct) {
///         _factory = new WebApplicationFactory&lt;Program&gt;().WithWebHostBuilder(host =&gt; host
///             .UseSetting("ConnectionStrings:Catalog", database.ConnectionString)
///             .UseSetting("Tenants:Directory", database.TenantDirectory));
///         return ValueTask.FromResult(_factory.Services);
///     }
/// }
///
/// public sealed class InvoiceTests(WorkspacesHost host) : IClassFixture&lt;WorkspacesHost&gt; {
///     [Fact]
///     public async Task IssuesAnInvoice() {
///         await using var scope = await host.BeginScopeAsync("acme", Users.Admin);
///         (await scope.SendAsync(new IssueInvoice.Command(100))).IsSuccess.Should().BeTrue();
///     }   // rolled back in acme's store
/// }
/// </code>
/// </example>
public abstract class TenantStoreTestFixture : ElarionTestFixture {
    /// <summary>The catalog's table of tenants, which a reset of the catalog keeps.</summary>
    private static readonly SchemaObjectName TenantsTable = new(null, "elarion_tenants");

    private readonly string[] _tenants;

    /// <summary>Creates the fixture over the server its catalogs come from, with the tenants every test starts with.</summary>
    /// <param name="server">The server: <c>PostgreSqlTestServer.Default</c>, <see cref="SqliteTestServer.Default"/>, or one of the run's own.</param>
    /// <param name="tenants">The tenants, by id; each is provisioned once and kept, emptied, between tests.</param>
    protected TenantStoreTestFixture(TestDatabaseServer server, params string[] tenants) : base(server) {
        ArgumentNullException.ThrowIfNull(tenants);
        foreach (var tenant in tenants) TenantIds.Validate(tenant);
        _tenants = [.. tenants.Distinct(StringComparer.Ordinal)];
    }

    /// <summary>The tenants every test starts with.</summary>
    public IReadOnlyList<string> Tenants => _tenants;

    /// <summary>
    /// Opens a test scope inside <paramref name="tenantId"/>: its SQL session is the tenant's store, in a transaction
    /// that is rolled back when the scope is disposed. A test that committed before this one is cleaned up first.
    /// </summary>
    /// <param name="tenantId">The tenant the scope is inside.</param>
    /// <param name="user">The caller the scope's handlers see; anonymous without one.</param>
    /// <param name="cancellationToken">Cancels the reset and the beginning of the transaction.</param>
    public ValueTask<ElarionTestScope> BeginScopeAsync(string tenantId, ClaimsPrincipal? user = null,
        CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        return BeginScopeInAsync(user, tenantId, cancellationToken);
    }

    /// <summary>
    /// Runs <paramref name="work"/> in a scope inside <paramref name="tenantId"/>, whose writes commit: to arrange data
    /// for an HTTP test, or to read what one wrote.
    /// </summary>
    /// <param name="tenantId">The tenant the scope is inside.</param>
    /// <param name="work">What to run with the scope's services.</param>
    /// <param name="user">The caller the scope's handlers see; anonymous without one.</param>
    /// <param name="cancellationToken">Passed to <paramref name="work"/>.</param>
    public Task RunInScopeAsync(string tenantId, Func<IServiceProvider, CancellationToken, Task> work,
        ClaimsPrincipal? user = null, CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        ArgumentNullException.ThrowIfNull(work);
        return RunInScopeInAsync<bool>(async (services, token) => {
            await work(services, token);
            return true;
        }, user, tenantId, cancellationToken);
    }

    /// <inheritdoc cref="RunInScopeAsync(string, Func{IServiceProvider, CancellationToken, Task}, ClaimsPrincipal, CancellationToken)"/>
    public Task<T> RunInScopeAsync<T>(string tenantId, Func<IServiceProvider, CancellationToken, Task<T>> work,
        ClaimsPrincipal? user = null, CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        return RunInScopeInAsync(work, user, tenantId, cancellationToken);
    }

    /// <summary>
    /// The durable jobs in <paramref name="tenantId"/>'s store, as <see cref="ElarionTestFixture.Jobs"/> gives them on a
    /// host with one database: listed as committed, and run on the test inside the tenant, with the host's worker off.
    /// </summary>
    /// <param name="tenantId">The tenant whose store holds the jobs.</param>
    public ElarionTestJobs JobsIn(string tenantId) {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        return new ElarionTestJobs(this, tenantId);
    }

    /// <summary>
    /// The mails in <paramref name="tenantId"/>'s store, as <see cref="ElarionTestFixture.Mail"/> gives them on a host with one
    /// store.
    /// </summary>
    /// <param name="tenantId">The tenant whose mails they are.</param>
    public ElarionTestMail MailIn(string tenantId) {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        return new ElarionTestMail(this, tenantId);
    }

    /// <summary>
    /// The webhook events published in <paramref name="tenantId"/>'s store, as <see cref="ElarionTestFixture.Webhooks"/> gives them on a host
    /// with one store.
    /// </summary>
    /// <param name="tenantId">The tenant whose events they are.</param>
    public ElarionTestWebhooks WebhooksIn(string tenantId) {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        return new ElarionTestWebhooks(this, tenantId);
    }

    /// <summary>
    /// The queues in <paramref name="tenantId"/>'s store, as <see cref="ElarionTestFixture.Queues"/> gives them on a host with
    /// one database.
    /// </summary>
    /// <param name="tenantId">The tenant whose store holds the messages.</param>
    public ElarionTestQueues QueuesIn(string tenantId) {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        return new ElarionTestQueues(this, tenantId);
    }

    /// <summary>
    /// The journals in <paramref name="tenantId"/>'s store, as <see cref="ElarionTestFixture.Journals"/> gives them on a host
    /// with one database.
    /// </summary>
    /// <param name="tenantId">The tenant whose store holds the entries.</param>
    public ElarionTestJournals JournalsIn(string tenantId) {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        return new ElarionTestJournals(this, tenantId);
    }

    /// <summary>
    /// The integration events in <paramref name="tenantId"/>'s store, as <see cref="ElarionTestFixture.Events"/> gives them on a
    /// host with one database.
    /// </summary>
    /// <param name="tenantId">The tenant whose store holds the events.</param>
    public ElarionTestEvents EventsIn(string tenantId) {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        return new ElarionTestEvents(this, tenantId);
    }

    /// <summary>
    /// The workflow runs in <paramref name="tenantId"/>'s store, as <see cref="ElarionTestFixture.Workflows"/> reads them on
    /// a host with one database: a run with its steps, read inside the tenant.
    /// </summary>
    /// <param name="tenantId">The tenant whose store holds the runs.</param>
    public ElarionTestWorkflows WorkflowsIn(string tenantId) {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        return new ElarionTestWorkflows(this, tenantId);
    }

    // A new catalog has no tenant yet: the declared ones are provisioned even when the database is new.
    private protected override Task PrepareDatabaseAsync(bool reused, CancellationToken cancellationToken) {
        return ResetDatabaseAsync(cancellationToken);
    }

    private protected override async Task ResetDatabaseAsync(CancellationToken cancellationToken) {
        var stores = Services.GetService<ITenantStores>()
                     ?? throw new InvalidOperationException(
                         "The host keeps no store per tenant; register AddElarionPostgreSqlTenantStores or AddElarionSqliteTenantStores over the test database, or derive from ElarionTestFixture.");
        var migrator = Services.GetRequiredService<ITenantStoreMigrator>();
        var catalog = Services.GetRequiredService<ITenantCatalog>();

        // The tenants a test provisioned, erased or left half-provisioned go first, while the catalog still names their
        // stores: dropped and forgotten, so their ids can be provisioned again.
        var known = await catalog.ListAsync(cancellationToken: cancellationToken);
        foreach (var tenant in known.Where(t => !_tenants.Contains(t.TenantId, StringComparer.Ordinal)
                                                || t.State == TenantState.Erased)) {
            if (tenant.State != TenantState.Erased) await stores.EraseAsync(tenant.TenantId, cancellationToken);
            await ForgetAsync(tenant.TenantId, cancellationToken);
        }

        // The catalog, but for its tenants: the base reset empties it and writes its required data again.
        await Database.ResetAsync(Services,
            ResetOptions with { KeptTables = [.. ResetOptions.KeptTables, TenantsTable] }, cancellationToken);

        foreach (var tenantId in _tenants) {
            var tenant = known.FirstOrDefault(t => t.TenantId == tenantId && t.State != TenantState.Erased);
            switch (tenant?.State) {
                case null or TenantState.Provisioning:
                    // Provisioning runs the plan and its required data on a new, empty store; a half-done one resumes.
                    await stores.ProvisionAsync(tenantId, cancellationToken: cancellationToken);
                    continue;
                case TenantState.Suspended:
                    await stores.ActivateAsync(tenantId, cancellationToken);
                    break;
            }

            await using var store = await migrator.OpenAsync(tenantId, cancellationToken);
            var empty = new SchemaEmptyOptions {
                KeptHistories = [.. store.Runner.DescribePlan().Select(stream => stream.History)],
                KeptTables = ResetOptions.KeptTables
            };
            if (tenant?.Location is { } location && Database.StoreConnectionString(location) is { } own)
                await EmptyAsTheLoginAsync(store.Tools, own, empty, cancellationToken);
            else
                await store.Tools.EmptyTablesAsync(empty, cancellationToken);
            await store.Runner.RunRepeatableStepsAsync(cancellationToken);
        }

        Services.GetService<IJournalTestSupport>()?.Forget();
    }

    // The store's tables are emptied over the store's own connection string, as ElarionTestDatabase.ResetAsync empties
    // the catalog: a host that runs as a module (spec 0089, FR-030) connects to the store with the module's role, which
    // may not empty another module's tables. The store's tools make the provider's registrations for it.
    private static async Task EmptyAsTheLoginAsync(IMigrationDatabaseTools tools, string connectionString,
        SchemaEmptyOptions options, CancellationToken cancellationToken) {
        await using var own = await tools.CreateScratchDatabaseAsync(connectionString, cancellationToken);
        var registrations = new ServiceCollection();
        own.Redirect(registrations);
        await using var provider = registrations.BuildServiceProvider();
        await provider.GetRequiredService<IMigrationDatabaseTools>().EmptyTablesAsync(options, cancellationToken);
    }

    // An erased tenant keeps its row, so that its id is never given out again; a test's tenant does not.
    private async Task ForgetAsync(string tenantId, CancellationToken cancellationToken) {
        await using var session = await Services.GetRequiredService<ISqlCatalogDatabase>().OpenSessionAsync(cancellationToken);
        await session.ExecuteAsync($"DELETE FROM elarion_tenant_logins WHERE tenant_id = {tenantId}", cancellationToken);
        await session.ExecuteAsync($"DELETE FROM elarion_tenants WHERE tenant_id = {tenantId}", cancellationToken);
    }
}
