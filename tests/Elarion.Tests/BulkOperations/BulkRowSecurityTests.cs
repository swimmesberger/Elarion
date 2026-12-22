using AwesomeAssertions;
using Elarion.EntityFrameworkCore.BulkOperations;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace Elarion.Tests.BulkOperations;

/// <summary>
/// The bulk fixture plus a login role without <c>SUPERUSER</c> and <c>BYPASSRLS</c>, and a forced row-level security
/// policy on <c>bulk_tenant_rows</c> and on <c>bulk_tenant_events</c> (whose key the database generates) that lets
/// the role read and write only the rows of its own tenant (its name).
/// </summary>
public sealed class BulkRowSecurityFixture : IAsyncLifetime {
    public const string Tenant = "bulk_tenant";

    private readonly BulkOperationsFixture _database = new();

    public bool IsAvailable => _database.IsAvailable;

    public string SkipReason => _database.SkipReason;

    /// <summary>The connection string of the role the policy applies to.</summary>
    public string TenantConnectionString { get; private set; } = "";

    public async ValueTask InitializeAsync() {
        await _database.InitializeAsync();
        if (!_database.IsAvailable) return;

        // A password of this fixture's own, for a role that lives only in this fixture's container.
        var password = Guid.NewGuid().ToString("N");
        await using var connection = new NpgsqlConnection(_database.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"""
             CREATE ROLE {Tenant} LOGIN PASSWORD '{password}' NOSUPERUSER NOBYPASSRLS;
             GRANT SELECT, INSERT, UPDATE ON bulk_tenant_rows TO {Tenant};
             ALTER TABLE bulk_tenant_rows ENABLE ROW LEVEL SECURITY;
             ALTER TABLE bulk_tenant_rows FORCE ROW LEVEL SECURITY;
             CREATE POLICY tenant_rows ON bulk_tenant_rows
                 USING ("Tenant" = current_user) WITH CHECK ("Tenant" = current_user);
             GRANT SELECT, INSERT ON bulk_tenant_events TO {Tenant};
             ALTER TABLE bulk_tenant_events ENABLE ROW LEVEL SECURITY;
             ALTER TABLE bulk_tenant_events FORCE ROW LEVEL SECURITY;
             CREATE POLICY tenant_events ON bulk_tenant_events
                 USING ("Tenant" = current_user) WITH CHECK ("Tenant" = current_user);
             """;
        await command.ExecuteNonQueryAsync();

        TenantConnectionString = new NpgsqlConnectionStringBuilder(_database.ConnectionString) {
            Username = Tenant, Password = password
        }.ConnectionString;
    }

    public ValueTask DisposeAsync() {
        return _database.DisposeAsync();
    }

    /// <summary>A context of the role the policy applies to.</summary>
    public BulkInsertDbContext CreateTenantContext() {
        return _database.CreateContext(TenantConnectionString);
    }

    /// <summary>A context of the container's superuser, which row-level security never applies to.</summary>
    public BulkInsertDbContext CreateOwnerContext() {
        return _database.CreateContext();
    }
}

/// <summary>
/// Spec 0090, FR-011: a bulk verb succeeds on a table whose row-level security applies to the connection's role,
/// where PostgreSQL refuses a direct <c>COPY</c>, and the policy checks every row.
/// </summary>
[Trait("Category", "Integration")]
public sealed class BulkRowSecurityTests(BulkRowSecurityFixture fixture) : IClassFixture<BulkRowSecurityFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static List<BulkTenantRow> NewRows(int count, string tenant = BulkRowSecurityFixture.Tenant) {
        return [
            .. Enumerable.Range(0, count)
                .Select(i => new BulkTenantRow { Id = Guid.CreateVersion7(), Tenant = tenant, Value = i })
        ];
    }

    private async Task<List<BulkTenantRow>> ReadAsync(IEnumerable<BulkTenantRow> rows) {
        var ids = rows.Select(r => r.Id).ToList();
        await using var owner = fixture.CreateOwnerContext();
        return await owner.TenantRows.AsNoTracking().Where(r => ids.Contains(r.Id)).ToListAsync(Ct);
    }

    [Fact]
    public async Task Spec0090_FR011_ThePolicyAppliesToTheRole_SoADirectCopyIsRefused() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        // The premise of the other tests: without the arrays or the staged path, the call would fail here.
        await using var connection = new NpgsqlConnection(fixture.TenantConnectionString);
        await connection.OpenAsync(Ct);
        var act = async () => {
            await using var importer = await connection.BeginBinaryImportAsync(
                """COPY bulk_tenant_rows ("Id", "Tenant", "Value") FROM STDIN (FORMAT BINARY)""", Ct);
            await importer.CompleteAsync(Ct);
        };

        (await act.Should().ThrowAsync<PostgresException>()).Which.SqlState
            .Should().Be(PostgresErrorCodes.FeatureNotSupported);
    }

    // Without a forced mechanism a list takes the arrays; staged is the path of a stream or a large source.
    [Theory]
    [InlineData(null)]
    [InlineData("Staged")]
    public async Task Spec0090_FR011_RowsThePolicyAllows_AreInserted(string? mechanism) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var rows = NewRows(20);
        await using var context = fixture.CreateTenantContext();
        using var forced = BulkMechanisms.Force(context, mechanism);
        var written = await context.TenantRows.ExecuteInsertAsync(rows, Ct);
        var more = NewRows(5);
        written += await context.TenantRows.ExecuteInsertAsync(more, Ct);

        written.Should().Be(25);
        (await ReadAsync([.. rows, .. more])).Should().BeEquivalentTo([.. rows, .. more]);
    }

    // Unforced, a stream and a list past the threshold ask whether the policy applies, on every call, and are staged
    // when it does; the direct copy would be refused.
    [Theory]
    [InlineData("stream")]
    [InlineData("list")]
    public async Task Spec0090_FR011_ASourceTheArraysDoNotTake_IsCheckedOnEveryCallAndStaged(string source) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var count = source == "list" ? BulkWriteExecutor.InsertArrayThreshold + 1 : 20;
        var rows = NewRows(count);
        var more = NewRows(count);
        await using var context = fixture.CreateTenantContext();
        var written = await InsertAsync(rows) + await InsertAsync(more);

        written.Should().Be(2 * count);
        (await ReadAsync([.. rows, .. more])).Should().HaveCount(2 * count);
        return;

        Task<long> InsertAsync(List<BulkTenantRow> batch) {
            return source == "list"
                ? context.TenantRows.ExecuteInsertAsync(batch, Ct)
                : context.TenantRows.ExecuteInsertAsync(batch.ToAsyncEnumerable(), Ct);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Staged")]
    public async Task Spec0090_FR011_OneRowThePolicyRefuses_FailsTheInsertAndStoresNone(string? mechanism) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        List<BulkTenantRow> rows = [.. NewRows(10), .. NewRows(1, "another_tenant"), .. NewRows(5)];
        await using var context = fixture.CreateTenantContext();
        using var forced = BulkMechanisms.Force(context, mechanism);
        var act = async () => await context.TenantRows.ExecuteInsertAsync(rows, Ct);

        (await act.Should().ThrowAsync<PostgresException>()).Which.SqlState
            .Should().Be(PostgresErrorCodes.InsufficientPrivilege, "the policy's check refuses the other tenant's row");
        (await ReadAsync(rows)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Staged")]
    public async Task Spec0090_FR011_RowsThePolicyAllows_AreUpserted(string? mechanism) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var stored = NewRows(5);
        await using (var owner = fixture.CreateOwnerContext()) await owner.TenantRows.ExecuteInsertAsync(stored, Ct);

        List<BulkTenantRow> incoming = [
            .. stored.Select(r => new BulkTenantRow { Id = r.Id, Tenant = r.Tenant, Value = r.Value + 100 }),
            .. NewRows(3)
        ];
        await using var context = fixture.CreateTenantContext();
        using var forced = BulkMechanisms.Force(context, mechanism);
        var written = await context.TenantRows.ExecuteUpsertAsync(incoming, Ct);

        written.Should().Be(8);
        (await ReadAsync(incoming)).Should().BeEquivalentTo(incoming);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Staged")]
    public async Task Spec0090_FR011_OneRowThePolicyRefuses_FailsTheUpsertAndStoresNothing(string? mechanism) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var stored = NewRows(3);
        await using (var owner = fixture.CreateOwnerContext()) await owner.TenantRows.ExecuteInsertAsync(stored, Ct);

        var fresh = NewRows(4);
        List<BulkTenantRow> incoming = [
            .. stored.Select(r => new BulkTenantRow { Id = r.Id, Tenant = r.Tenant, Value = r.Value + 100 }),
            .. fresh,
            .. NewRows(1, "another_tenant")
        ];
        await using var context = fixture.CreateTenantContext();
        using var forced = BulkMechanisms.Force(context, mechanism);
        var act = async () => await context.TenantRows.ExecuteUpsertAsync(incoming, Ct);

        (await act.Should().ThrowAsync<PostgresException>()).Which.SqlState
            .Should().Be(PostgresErrorCodes.InsufficientPrivilege);
        (await ReadAsync(fresh)).Should().BeEmpty();
        (await ReadAsync(stored)).Should().BeEquivalentTo(stored, "the stored rows are not updated");
    }

    private static List<BulkTenantEvent> NewEvents(int count, string tenant = BulkRowSecurityFixture.Tenant) {
        var start = Random.Shared.Next(1_000_000, int.MaxValue - 1_000);
        return [.. Enumerable.Range(0, count).Select(i => new BulkTenantEvent { Tenant = tenant, Value = start + i })];
    }

    private async Task<List<BulkTenantEvent>> ReadEventsAsync(IEnumerable<BulkTenantEvent> events) {
        var values = events.Select(e => e.Value).ToList();
        await using var owner = fixture.CreateOwnerContext();
        return await owner.TenantEvents.AsNoTracking().Where(e => values.Contains(e.Value)).ToListAsync(Ct);
    }

    // Spec 0090, FR-011, FR-024: the read-back insert of a key the database generates is a MERGE, whose insert the
    // policy's WITH CHECK checks as it checks an INSERT; its RETURNING passes the policy's USING.
    [Theory]
    [InlineData(null)]
    [InlineData("Staged")]
    public async Task Spec0090_FR011_FR024_UnderTheForcedPolicy_AReadBackInsertAssignsTheGeneratedKeys(string? mechanism) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var events = NewEvents(15);
        await using var context = fixture.CreateTenantContext();
        using var forced = BulkMechanisms.Force(context, mechanism);
        (await context.TenantEvents.ExecuteInsertReadBackAsync(events, Ct)).Should().Be(15);

        events.Select(e => e.Id).Should().OnlyHaveUniqueItems().And.AllSatisfy(id => id.Should().BePositive());
        (await ReadEventsAsync(events)).Should().BeEquivalentTo(events);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Staged")]
    public async Task Spec0090_FR011_FR024_UnderTheForcedPolicy_ARefusedRow_FailsTheReadBack_AndAssignsNothing(
        string? mechanism) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        List<BulkTenantEvent> events = [.. NewEvents(5), .. NewEvents(1, "another_tenant"), .. NewEvents(5)];
        await using var context = fixture.CreateTenantContext();
        using var forced = BulkMechanisms.Force(context, mechanism);
        var act = async () => await context.TenantEvents.ExecuteInsertReadBackAsync(events, Ct);

        (await act.Should().ThrowAsync<PostgresException>()).Which.SqlState
            .Should().Be(PostgresErrorCodes.InsufficientPrivilege, "the policy checks the MERGE insert");
        events.Should().AllSatisfy(e => e.Id.Should().Be(0));
        (await ReadEventsAsync(events)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Staged")]
    public async Task Spec0090_FR011_FR024_UnderTheForcedPolicy_AReadBackUpsertWritesAndAssigns(string? mechanism) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);

        var stored = NewRows(4);
        await using (var owner = fixture.CreateOwnerContext()) await owner.TenantRows.ExecuteInsertAsync(stored, Ct);
        List<BulkTenantRow> incoming = [
            .. stored.Select(r => new BulkTenantRow { Id = r.Id, Tenant = r.Tenant, Value = r.Value + 100 }),
            .. NewRows(3)
        ];

        await using var context = fixture.CreateTenantContext();
        using var forced = BulkMechanisms.Force(context, mechanism);
        (await context.TenantRows.ExecuteUpsertReadBackAsync(incoming, Ct)).Should().Be(7);

        (await ReadAsync(incoming)).Should().BeEquivalentTo(incoming);
    }
}
