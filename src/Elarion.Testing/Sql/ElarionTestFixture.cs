using System.Security.Claims;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Migrations;
using Elarion.Webhooks;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Testing.Sql;

/// <summary>
/// The test fixture of an application on the SQL session (ADR-0154): a migrated database of its own, leased from a
/// <see cref="TestDatabaseServer"/> for as long as the fixture lives, the host under test started against it, and a
/// clean state for every test. Subclass it once per application, start the host in <see cref="StartHostAsync"/>, and
/// share one instance among the tests of a class (xUnit: a class fixture). Independent of the test framework: it is
/// initialized with <see cref="InitializeAsync"/> and disposed with <see cref="DisposeAsync"/>, which an xUnit
/// <c>IAsyncLifetime</c> binds to without code.
/// </summary>
/// <remarks>
/// <para>
/// A test picks one of two clean states. A test that runs handlers in a <see cref="BeginScopeAsync">test scope</see>
/// gets a transaction that is rolled back afterwards. A test whose code commits — HTTP requests, background services,
/// jobs and integration events — calls <see cref="ResetAsync"/> first, which empties the tables and writes the required data again. The
/// fixture remembers that a test committed, and the next test scope resets first, so the two kinds of test mix in one
/// class.
/// </para>
/// <para>
/// When the server cannot start (no container runtime), <see cref="InitializeAsync"/> does not throw: it records
/// <see cref="UnavailableReason"/>, and a test skips on it.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// public sealed class OrdersHost() : ElarionTestFixture(PostgreSqlTestServer.Default), IAsyncLifetime {
///     private WebApplicationFactory&lt;Program&gt;? _factory;
///
///     protected override ValueTask&lt;IServiceProvider&gt; StartHostAsync(ElarionTestDatabase database, CancellationToken ct) {
///         _factory = new WebApplicationFactory&lt;Program&gt;().WithWebHostBuilder(host =&gt;
///             host.UseSetting("ConnectionStrings:Orders", database.ConnectionString));
///         return ValueTask.FromResult(_factory.Services);
///     }
///
///     protected override async ValueTask StopHostAsync() {
///         if (_factory is not null) await _factory.DisposeAsync();
///     }
/// }
///
/// public sealed class OrderTests(OrdersHost host) : IClassFixture&lt;OrdersHost&gt; {
///     [Fact]
///     public async Task PlacesAnOrder() {
///         Assert.SkipWhen(host.UnavailableReason is not null, host.UnavailableReason ?? "");
///         await using var scope = await host.BeginScopeAsync(Users.Admin);
///         var placed = await scope.SendAsync(new PlaceOrder.Command("book"));
///         placed.IsSuccess.Should().BeTrue();
///     }   // rolled back
/// }
/// </code>
/// </example>
public abstract class ElarionTestFixture : IAsyncDisposable {
    private readonly TestDatabaseServer _server;
    private TestDatabaseLease? _lease;
    private IServiceProvider? _services;
    private SqlStatementLog? _statements;
    private ElarionTestJobs? _jobs;
    private ElarionTestMail? _mail;
    private ElarionTestWebhooks? _webhooks;
    private ElarionTestQueues? _queues;
    private ElarionTestJournals? _journals;
    private ElarionTestEvents? _events;
    private ElarionTestWorkflows? _workflows;
    private bool _hostStarted;
    private bool _committed;
    private int _disposed;

    /// <summary>Creates the fixture over the server its databases come from.</summary>
    /// <param name="server">The server: <c>PostgreSqlTestServer.Default</c>, <see cref="SqliteTestServer.Default"/>, or one of the run's own.</param>
    protected ElarionTestFixture(TestDatabaseServer server) {
        ArgumentNullException.ThrowIfNull(server);
        _server = server;
    }

    /// <summary>
    /// The pool the fixture's database is leased from: fixtures of one application share one, so a database migrated
    /// by a fixture that ended serves the next. Defaults to the fixture type's name; fixtures of the same application
    /// that are different types return one name to share their databases.
    /// </summary>
    protected virtual string DatabasePool => GetType().FullName ?? GetType().Name;

    /// <summary>What <see cref="ResetAsync"/> keeps besides the plan's histories; defaults to nothing.</summary>
    protected virtual TestDatabaseResetOptions ResetOptions { get; } = new();

    /// <summary>
    /// Why the fixture has no database, when its server could not start: a test skips with it as the reason.
    /// <see langword="null"/> when the fixture is ready.
    /// </summary>
    public string? UnavailableReason { get; private set; }

    /// <summary>The fixture's database.</summary>
    /// <exception cref="InvalidOperationException">The fixture is not initialized, or its server is unavailable.</exception>
    public ElarionTestDatabase Database => _lease?.Database ?? throw NotReady();

    /// <summary>The root services of the host under test.</summary>
    /// <exception cref="InvalidOperationException">The fixture is not initialized, or its server is unavailable.</exception>
    public IServiceProvider Services => _services ?? throw NotReady();

    /// <summary>The statements sent to the fixture's database since the current test began (see <see cref="SqlStatementLog"/>).</summary>
    /// <exception cref="InvalidOperationException">The fixture is not initialized, or its server is unavailable.</exception>
    public SqlStatementLog Statements => _statements ?? throw NotReady();

    /// <summary>
    /// The durable jobs of the host (spec 0068, FR-049): the committed ones of a command, and a run of the due ones on
    /// the test, without a worker. Running them commits, so the next test scope starts from a reset. Under a store per
    /// tenant, <see cref="TenantStoreTestFixture.JobsIn"/> gives them for one tenant.
    /// </summary>
    public ElarionTestJobs Jobs => _jobs ??= new ElarionTestJobs(this, null);

    /// <summary>
    /// The queues of the host (spec 0126, FR-029): the committed messages of a type, and a run of the due ones on the test,
    /// without a worker. Running them commits, so the next test scope starts from a reset. Under a store per tenant,
    /// <see cref="TenantStoreTestFixture.QueuesIn"/> gives them for one tenant.
    /// </summary>
    public ElarionTestQueues Queues => _queues ??= new ElarionTestQueues(this, null);

    /// <summary>
    /// The mails of the host (spec 0158, FR-044): which ones were enqueued, with their text, links and files, and what the mail
    /// service answers next. Under a store per tenant, <see cref="TenantStoreTestFixture.MailIn"/> gives them for one tenant.
    /// </summary>
    public ElarionTestMail Mail => _mail ??= new ElarionTestMail(this, null);

    /// <summary>
    /// The webhook events the host published (spec 0159), as a receiver gets them, whether an endpoint chose them or not. Under a store per
    /// tenant, <see cref="TenantStoreTestFixture.WebhooksIn"/> gives them for one tenant.
    /// </summary>
    public ElarionTestWebhooks Webhooks => _webhooks ??= new ElarionTestWebhooks(this, null);

    /// <summary>
    /// The journals of the host (spec 0113, FR-030): the committed entries of one, and a run of its consumers on the test,
    /// without a worker. Running them commits, so the next test scope starts from a reset. Under a store per tenant,
    /// <see cref="TenantStoreTestFixture.JournalsIn"/> gives them for one tenant.
    /// </summary>
    public ElarionTestJournals Journals => _journals ??= new ElarionTestJournals(this, null);

    /// <summary>
    /// The integration events of the host (spec 0127, FR-012): the committed ones of a type, and a run of their deliveries on
    /// the test, without a worker. Running them commits, so the next test scope starts from a reset. Under a store per tenant,
    /// <see cref="TenantStoreTestFixture.EventsIn"/> gives them for one tenant.
    /// </summary>
    public ElarionTestEvents Events => _events ??= new ElarionTestEvents(this, null);

    /// <summary>
    /// The workflow runs of the host (spec 0083, FR-040): a run with its steps, as committed, after
    /// <see cref="ElarionTestJobs.RunDueAsync(CancellationToken)"/> advanced it. Under a store per tenant,
    /// <see cref="TenantStoreTestFixture.WorkflowsIn"/> reads the runs of one tenant.
    /// </summary>
    public ElarionTestWorkflows Workflows => _workflows ??= new ElarionTestWorkflows(this, null);

    /// <summary>
    /// Leases a database, starts the host against it and migrates it; a database an earlier fixture used is reset.
    /// When the server is unavailable it sets <see cref="UnavailableReason"/> instead of throwing.
    /// </summary>
    public async ValueTask InitializeAsync() {
        if (_lease is not null || UnavailableReason is not null) return;

        try {
            _lease = await _server.LeaseAsync(DatabasePool);
        }
        catch (TestDatabaseUnavailableException ex) {
            UnavailableReason = ex.Message;
            return;
        }

        try {
            _services = await StartHostAsync(_lease.Database, CancellationToken.None);
            _hostStarted = true;
            _services.GetService<IWebhookTestSupport>()?.KeepEveryEvent();
            await _lease.Database.MigrateAsync(_services);
            await PrepareDatabaseAsync(_lease.Reused, CancellationToken.None);
            _statements = SqlStatementLog.Start(_lease.Database);
        }
        catch {
            // A host that did not start may have left the database half-migrated: it is not returned to the pool.
            _lease.Discard();
            await DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Starts the host under test against <paramref name="database"/> and returns its root services: give the host
    /// <see cref="ElarionTestDatabase.ConnectionString"/> as its connection string, or call
    /// <see cref="ElarionTestDatabase.Redirect"/> on its services. The fixture migrates the database afterwards, so
    /// a host that migrates on start and one that does not both work.
    /// </summary>
    /// <param name="database">The fixture's database.</param>
    /// <param name="cancellationToken">Cancels the start.</param>
    protected abstract ValueTask<IServiceProvider> StartHostAsync(ElarionTestDatabase database,
        CancellationToken cancellationToken);

    /// <summary>Stops the host <see cref="StartHostAsync"/> started; the default disposes nothing.</summary>
    protected virtual ValueTask StopHostAsync() {
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Empties the tables and writes the required data again (<see cref="ElarionTestDatabase.ResetAsync"/>), and
    /// clears <see cref="Statements"/>: the clean state of a test whose code commits. Call it first in such a test.
    /// </summary>
    /// <param name="cancellationToken">Cancels the reset.</param>
    public async Task ResetAsync(CancellationToken cancellationToken = default) {
        await ResetDatabaseAsync(cancellationToken);
        Statements.Clear();
        // The test that asked for a reset commits from here on; the next test scope starts from a reset of its own.
        _committed = true;
    }

    /// <summary>
    /// Records that the current test commits, as <see cref="ResetAsync"/> does without resetting: the next test scope
    /// starts from a reset. For a fixture that hands out something whose calls commit, as the web fixture does with an HTTP
    /// client.
    /// </summary>
    protected internal void MarkCommitted() {
        _committed = true;
    }

    /// <summary>
    /// Opens a test scope: a scope of the host whose SQL session began a transaction that is rolled back when the scope
    /// is disposed. <paramref name="user"/> is the caller the scope's handlers see (the scope is seeded like a
    /// transport's); without one the caller is anonymous. A test that committed before this one is cleaned up first.
    /// </summary>
    /// <param name="user">The caller, with the claims and roles the handlers' permissions ask for.</param>
    /// <param name="cancellationToken">Cancels the reset and the beginning of the transaction.</param>
    /// <exception cref="InvalidOperationException">The host's unit of work cannot roll back (no SQL session registered).</exception>
    public ValueTask<ElarionTestScope> BeginScopeAsync(ClaimsPrincipal? user = null,
        CancellationToken cancellationToken = default) {
        return BeginScopeInAsync(user, null, cancellationToken);
    }

    /// <summary>A test scope, inside <paramref name="tenantId"/> when one is given (<see cref="TenantStoreTestFixture"/>).</summary>
    private protected async ValueTask<ElarionTestScope> BeginScopeInAsync(ClaimsPrincipal? user, string? tenantId,
        CancellationToken cancellationToken) {
        if (_committed) {
            await ResetDatabaseAsync(cancellationToken);
            _committed = false;
        }

        Statements.Clear();
        var scope = CreateScope(user, tenantId);
        try {
            var unitOfWork = scope.ServiceProvider.GetService<IUnitOfWork>();
            if (unitOfWork is not { SupportsRollback: true })
                throw new InvalidOperationException(
                    "The host's unit of work cannot roll back; register the database for the SQL session (AddElarionPostgreSql, AddElarionSqlite) so that a test scope can.");

            var transaction = await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, cancellationToken);
            if (!transaction.RollsBack) {
                await transaction.DisposeAsync();
                throw new InvalidOperationException(
                    "A test scope in no tenant has no database to roll back: the host keeps a store per tenant. Begin the scope in a tenant, or run the work with RunInScopeAsync, which commits.");
            }

            return new ElarionTestScope(scope, transaction);
        }
        catch {
            await scope.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Runs <paramref name="work"/> in a scope of the host, seeded with <paramref name="user"/>, whose writes commit as
    /// the handlers commit them: to arrange data for an HTTP test, or to read what one wrote.
    /// </summary>
    /// <param name="work">What to run with the scope's services.</param>
    /// <param name="user">The caller the scope's handlers see; anonymous without one.</param>
    /// <param name="cancellationToken">Passed to <paramref name="work"/>.</param>
    public Task RunInScopeAsync(Func<IServiceProvider, CancellationToken, Task> work, ClaimsPrincipal? user = null,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(work);
        return RunInScopeInAsync<bool>(async (services, token) => {
            await work(services, token);
            return true;
        }, user, null, cancellationToken);
    }

    /// <inheritdoc cref="RunInScopeAsync(Func{IServiceProvider, CancellationToken, Task}, ClaimsPrincipal, CancellationToken)"/>
    public Task<T> RunInScopeAsync<T>(Func<IServiceProvider, CancellationToken, Task<T>> work,
        ClaimsPrincipal? user = null, CancellationToken cancellationToken = default) {
        return RunInScopeInAsync(work, user, null, cancellationToken);
    }

    /// <summary>Runs work in a scope that commits, inside <paramref name="tenantId"/> when one is given.</summary>
    private protected async Task<T> RunInScopeInAsync<T>(Func<IServiceProvider, CancellationToken, Task<T>> work,
        ClaimsPrincipal? user, string? tenantId, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(work);
        _committed = true;
        await using var scope = CreateScope(user, tenantId);
        return await work(scope.ServiceProvider, cancellationToken);
    }

    /// <summary>
    /// Loads the application's seed data (<see cref="ISeedData"/>, what <c>db seed</c> loads) into the fixture's
    /// database; it commits, so the next test scope starts from a reset.
    /// </summary>
    /// <param name="cancellationToken">Cancels the seeds.</param>
    public async Task SeedAsync(CancellationToken cancellationToken = default) {
        _committed = true;
        await Services.SeedAsync(cancellationToken);
    }

    /// <summary>Stops the host and returns the database to its pool.</summary>
    public async ValueTask DisposeAsync() {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        try {
            _statements?.Dispose();
            if (_hostStarted) await StopHostAsync();
        }
        finally {
            if (_lease is not null) await _lease.DisposeAsync();
            GC.SuppressFinalize(this);
        }
    }

    /// <summary>
    /// Brings the database to the clean state after <see cref="InitializeAsync"/> migrated it: a database an earlier
    /// fixture used is reset, a new one is left as the plan made it.
    /// </summary>
    /// <param name="reused">Whether an earlier fixture used the database.</param>
    /// <param name="cancellationToken">Cancels the work.</param>
    private protected virtual Task PrepareDatabaseAsync(bool reused, CancellationToken cancellationToken) {
        return reused ? ResetDatabaseAsync(cancellationToken) : Task.CompletedTask;
    }

    /// <summary>The clean state of a test whose code commits: <see cref="ElarionTestDatabase.ResetAsync"/> by default.</summary>
    /// <param name="cancellationToken">Cancels the reset.</param>
    private protected virtual Task ResetDatabaseAsync(CancellationToken cancellationToken) {
        return Database.ResetAsync(Services, ResetOptions, cancellationToken);
    }

    internal AsyncServiceScope CreateScope(ClaimsPrincipal? user, string? tenantId) {
        var context = new DispatchScopeContext();
        if (user is not null) context.Set(user);
        var scope = Services.CreateDispatchScope(context);
        if (tenantId is null) return scope;

        try {
            // The scope ends inside its tenant; the handle is not restored before the scope is disposed.
            _ = scope.ServiceProvider.GetRequiredService<ITenantContext>().Scope(tenantId);
            return scope;
        }
        catch {
            scope.Dispose();
            throw;
        }
    }

    private InvalidOperationException NotReady() {
        return new InvalidOperationException(UnavailableReason is { } reason
            ? $"The test database is unavailable: {reason}"
            : "The fixture is not initialized; call InitializeAsync first.");
    }
}
