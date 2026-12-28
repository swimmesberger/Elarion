using System.Data.Common;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.MultiTenancy;
using Elarion.Sql;
using Elarion.Sql.Sqlite;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>
/// The acceptance scenarios of spec 0042 (rows per tenant on the SQL tier) that hold on every supported database: two
/// tenants, each statement kind of a tenant-scoped record, the stamped insert, the refused statement without a tenant,
/// the system scope and the tenant of a hand-written statement. A derived class per database.
/// </summary>
public abstract class SqlTenantRowsTests {
    /// <summary>The tables of the tenant-scoped records, in a dialect both databases accept.</summary>
    internal const string Schema =
        """
        CREATE TABLE tenant_projects (
            id uuid PRIMARY KEY,
            tenant_id uuid NOT NULL,
            name text NOT NULL
        );
        CREATE TABLE tenant_tasks (
            id uuid PRIMARY KEY,
            project_id uuid NOT NULL,
            tenant_id uuid NOT NULL,
            title text NOT NULL,
            version int NOT NULL
        );
        CREATE TABLE tenant_labels (
            code text PRIMARY KEY,
            workspace text NOT NULL,
            text text NOT NULL
        );
        """;

    protected static readonly string TenantA = Guid.CreateVersion7().ToString();
    protected static readonly string TenantB = Guid.CreateVersion7().ToString();

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected abstract bool IsAvailable { get; }

    protected abstract string SkipReason { get; }

    /// <summary>A session over the database whose statements run in <paramref name="tenant"/>.</summary>
    private protected abstract SqlSession NewSession(ITenantContext? tenant);

    protected void SkipUnlessAvailable() {
        Assert.SkipUnless(IsAvailable, SkipReason);
    }

    /// <summary>A tenant context in <paramref name="tenantId"/>, or in none.</summary>
    protected static TenantContext Tenant(string? tenantId) {
        var context = new TenantContext(new NoTenantResolver());
        if (tenantId is not null) context.Scope(tenantId);
        return context;
    }

    private protected SqlSession As(string? tenantId) {
        return NewSession(Tenant(tenantId));
    }

    private static TenantProject NewProject(string name) {
        return new TenantProject { Id = Guid.CreateVersion7(), Name = name };
    }

    [Fact]
    public async Task Insert_StampsTheCurrentTenant_AndAnotherTenantNeverReadsTheRow() {
        SkipUnlessAvailable();
        TenantProject stored;
        await using (var a = As(TenantA)) {
            stored = await a.InsertAsync(NewProject("a"), Ct);
            stored.TenantId.Should().Be(Guid.Parse(TenantA));
            (await a.FindAsync(TenantProject.ByKey(stored.Id), Ct)).Should().Be(stored);
        }

        await using var b = As(TenantB);
        (await b.FindAsync(TenantProject.ByKey(stored.Id), Ct)).Should().BeNull();
        (await b.FindManyAsync(TenantProject.ByKeys([stored.Id]), Ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task Insert_OfARowOfAnotherTenant_Throws_AndWritesNothing() {
        SkipUnlessAvailable();
        var project = NewProject("b's") with { TenantId = Guid.Parse(TenantB) };
        await using var a = As(TenantA);

        var insert = async () => await a.InsertAsync(project, Ct);

        await insert.Should().ThrowAsync<TenantScopeViolationException>();
        await using var system = NewSession(SystemScope());
        (await system.FindAsync(TenantProject.ByKey(project.Id), Ct)).Should().BeNull();
    }

    [Fact]
    public async Task WritesByKey_OfAnotherTenantsRow_ChangeNothing() {
        SkipUnlessAvailable();
        TenantProject project;
        TenantTask task;
        await using (var a = As(TenantA)) {
            project = await a.InsertAsync(NewProject("a"), Ct);
            task = await a.InsertAsync(
                new TenantTask { Id = Guid.CreateVersion7(), ProjectId = project.Id, Title = "a" }, Ct);
        }

        await using (var b = As(TenantB)) {
            (await b.DeleteAsync(TenantProject.ByKey(project.Id), Ct)).Should().BeFalse();
            (await b.UpdateAsync(TenantTask.ByKey(task.Id), TenantTask.Set.Title("b"))).Should().BeFalse();
            // The row as B would write it: its own tenant, A's key.
            var asB = task with { TenantId = Guid.Parse(TenantB), Title = "b" };
            (await b.UpdateAsync(asB, Ct)).IsSuccess.Should().BeFalse();
            (await b.OverwriteAsync(project with { TenantId = Guid.Parse(TenantB), Name = "b" }, Ct)).IsSuccess
                .Should().BeFalse();
            // A's row as A read it names A: B may not write it at all.
            var overwrite = async () => await b.OverwriteAsync(project with { Name = "b" }, Ct);
            await overwrite.Should().ThrowAsync<TenantScopeViolationException>();
        }

        await using var check = As(TenantA);
        (await check.FindAsync(TenantProject.ByKey(project.Id), Ct)).Should().Be(project);
        (await check.FindAsync(TenantTask.ByKey(task.Id), Ct)).Should().Be(task);
    }

    [Fact]
    public async Task UpsertAndInsertOrGet_OfAKeyAnotherTenantHolds_Throw_AndLeaveItsRow() {
        SkipUnlessAvailable();
        var code = "l" + Guid.CreateVersion7().ToString("N")[^10..];
        TenantLabel label;
        await using (var a = As(TenantA)) {
            label = await a.UpsertAsync(new TenantLabel { Code = code, Text = "a" }, Ct);
            label.Workspace.Should().Be(TenantA);
            (await a.UpsertAsync(label with { Text = "a2" }, Ct)).Text.Should().Be("a2");
        }

        await using (var b = As(TenantB)) {
            var upsert = async () => await b.UpsertAsync(new TenantLabel { Code = code, Text = "b" }, Ct);
            await upsert.Should().ThrowAsync<TenantScopeViolationException>();
            var insertOrGet = async () => await b.InsertOrGetAsync(new TenantLabel { Code = code, Text = "b" }, Ct);
            await insertOrGet.Should().ThrowAsync<TenantScopeViolationException>();
        }

        await using var check = As(TenantA);
        (await check.FindAsync(TenantLabel.ByKey(code), Ct))!.Text.Should().Be("a2");
    }

    // Spec 0140, FR-012: as the upsert of one row, and nothing of the call is stored.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task UpsertMany_StampsTheTenant_AndAKeyAnotherTenantHolds_Throws_AndStoresNoRow(bool stream, bool inUnitOfWork) {
        SkipUnlessAvailable();
        var prefix = "u" + Guid.CreateVersion7().ToString("N")[^10..];
        TenantLabel Label(string code, string text) => new() { Code = prefix + code, Text = text };
        ValueTask<int> UpsertAsync(SqlSession session, params TenantLabel[] rows) =>
            stream ? session.UpsertManyAsync(rows.ToAsyncEnumerable(), Ct) : session.UpsertManyAsync(rows, Ct);
        await using (var a = As(TenantA)) {
            (await UpsertAsync(a, Label("1", "a"), Label("2", "a"))).Should().Be(2);
            (await UpsertAsync(a, Label("2", "a2"))).Should().Be(1);
        }

        await using (var b = As(TenantB)) {
            IUnitOfWork unitOfWork = b;
            await using var scope = inUnitOfWork ? await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct) : null;
            var upsert = async () => await UpsertAsync(b, Label("0", "b"), Label("2", "b"), Label("3", "b"));
            await upsert.Should().ThrowAsync<TenantScopeViolationException>();
            var foreign = async () => await UpsertAsync(b, Label("3", "b"), Label("4", "b") with { Workspace = TenantA });
            await foreign.Should().ThrowAsync<TenantScopeViolationException>();
            if (stream || scope is null) return;

            // The refused writes left nothing in the caller's transaction either, which goes on.
            (await b.FindManyAsync(TenantLabel.TenantRows, Ct)).Should().NotContain(row => row.Code.StartsWith(prefix));
            await scope.CommitAsync(Ct);
        }

        await using var check = As(TenantA);
        (await check.FindManyAsync(TenantLabel.ByKeys([prefix + "0", prefix + "1", prefix + "2", prefix + "3"]), Ct))
            .Select(row => row.Text).Should().Equal("a", "a2");
    }

    // Spec 0140, FR-013.
    [Fact]
    public async Task UpsertMany_AClauseThatUpdatesWithoutTheTenantColumn_IsRefused() {
        SkipUnlessAvailable();
        await using var a = As(TenantA);

        var upsert = async () => await a.UpsertManyAsync([new TenantLabel { Code = "x", Text = "x" }],
            $"ON CONFLICT (code) DO UPDATE SET text = EXCLUDED.text", Ct);

        (await upsert.Should().ThrowAsync<TenantScopeViolationException>()).WithMessage("*'workspace'*");
    }

    [Fact]
    public async Task ManyRowsAndChildren_AreTheTenantsOwn() {
        SkipUnlessAvailable();
        TenantProject a1, b1;
        await using (var a = As(TenantA)) {
            a1 = await a.InsertAsync(NewProject("a1"), Ct);
            (await a.InsertManyAsync(
                [new TenantTask { Id = Guid.CreateVersion7(), ProjectId = a1.Id, Title = "a" }], cancellationToken: Ct)).Should().Be(1);
        }

        await using (var b = As(TenantB)) {
            b1 = await b.InsertAsync(NewProject("b1"), Ct);
            (await b.FindChildrenAsync(TenantTask.ForeignKeys.TenantProject, TenantProject.ByKeys([a1.Id]), Ct))
                .Should().BeEmpty();
            (await b.DeleteManyAsync([TenantProject.ByKey(a1.Id), TenantProject.ByKey(b1.Id)], Ct)).Should().Be(1);
        }

        await using var check = As(TenantA);
        (await check.FindAsync(TenantProject.ByKey(a1.Id), Ct)).Should().NotBeNull();
        var children = await check.FindChildrenAsync(TenantTask.ForeignKeys.TenantProject, [a1], Ct);
        children.Count.Should().Be(1);
    }

    [Fact]
    public async Task AStatementWithoutATenant_IsRefused() {
        SkipUnlessAvailable();
        await using var none = As(null);
        var find = async () => await none.FindAsync(TenantProject.ByKey(Guid.CreateVersion7()), Ct);
        (await find.Should().ThrowAsync<TenantScopeViolationException>()).Which.Message.Should()
            .Contain("TenantProject");

        await using var unaware = NewSession(null);
        var insert = async () => await unaware.InsertAsync(NewProject("none"), Ct);
        await insert.Should().ThrowAsync<TenantScopeViolationException>();
    }

    [Fact]
    public async Task TheSystemScope_SeesEveryTenant_AndWritesOnlyRowsThatNameOne() {
        SkipUnlessAvailable();
        TenantProject a1, b1;
        await using (var a = As(TenantA)) a1 = await a.InsertAsync(NewProject("a1"), Ct);
        await using (var b = As(TenantB)) b1 = await b.InsertAsync(NewProject("b1"), Ct);

        await using var system = NewSession(SystemScope());
        (await system.FindManyAsync(TenantProject.ByKeys([a1.Id, b1.Id]), Ct)).Should().HaveCount(2);
        var unnamed = async () => await system.InsertAsync(NewProject("nobody's"), Ct);
        await unnamed.Should().ThrowAsync<TenantScopeViolationException>();
        var named = await system.InsertAsync(NewProject("b2") with { TenantId = Guid.Parse(TenantB) }, Ct);
        named.TenantId.Should().Be(Guid.Parse(TenantB));
        (await system.DeleteAsync(TenantProject.ByKey(named.Id), Ct)).Should().BeTrue();
    }

    [Fact]
    public async Task TheTenantRows_AreTheCurrentTenantsOwn_ReadInOrder_AndDeletedWithoutTouchingAnother() {
        SkipUnlessAvailable();
        // Tenants of this test alone: the PostgreSQL tables are shared by the tests of the class.
        var a = Guid.CreateVersion7().ToString();
        var b = Guid.CreateVersion7().ToString();
        await using (var inA = As(a)) (await inA.InsertManyAsync([NewProject("a2"), NewProject("a1")], Ct)).Should().Be(2);
        await using (var inB = As(b)) await inB.InsertAsync(NewProject("b1"), Ct);

        await using (var inA = As(a)) {
            var ordered = await inA.FindManyAsync(TenantProject.TenantRows, SqlOrderBy.Ascending(TenantProject.SqlColumns.Name), Ct);
            ordered.Select(static p => p.Name).Should().Equal("a1", "a2");
            ordered.Should().OnlyContain(p => p.TenantId == Guid.Parse(a));
            (await inA.FindManyAsync(TenantProject.TenantRows, Ct)).Should().HaveCount(2);
            var page = await inA.QueryAsync<TenantProject>(
                $"{TenantProject.TenantRows.Select(inA)} {SqlOrderBy.Descending(TenantProject.SqlColumns.Name)}", Ct);
            page.Select(static p => p.Name).Should().Equal("a2", "a1");

            (await inA.DeleteManyAsync(TenantProject.TenantRows, Ct)).Should().Be(2);
            (await inA.FindManyAsync(TenantProject.TenantRows, Ct)).Should().BeEmpty();
        }

        await using var check = As(b);
        (await check.FindManyAsync(TenantProject.TenantRows, Ct)).Should().ContainSingle().Which.Name.Should().Be("b1");
    }

    [Fact]
    public async Task TheTenantRows_InTheSystemScopeOrWithoutATenant_AreRefused_AndNoRowIsDeleted() {
        SkipUnlessAvailable();
        var a = Guid.CreateVersion7().ToString();
        await using (var inA = As(a)) await inA.InsertAsync(NewProject("kept"), Ct);

        await using (var system = NewSession(SystemScope())) {
            var delete = async () => await system.DeleteManyAsync(TenantProject.TenantRows, Ct);
            (await delete.Should().ThrowAsync<TenantScopeViolationException>()).Which.Message.Should()
                .Contain("system scope").And.Contain("Scope(id)");
            var find = async () => await system.FindManyAsync(TenantProject.TenantRows, Ct);
            await find.Should().ThrowAsync<TenantScopeViolationException>();
            var select = () => TenantProject.TenantRows.Select(system);
            select.Should().Throw<TenantScopeViolationException>();
        }

        await using (var none = As(null)) {
            var delete = async () => await none.DeleteManyAsync(TenantProject.TenantRows, Ct);
            await delete.Should().ThrowAsync<TenantScopeViolationException>();
        }

        await using var check = As(a);
        (await check.FindManyAsync(TenantProject.TenantRows, Ct)).Should().ContainSingle().Which.Name.Should().Be("kept");
    }

    [Fact]
    public async Task ReplacingTheTenantRows_InOneUnitOfWork_KeepsTheOldRowsWhenTheInsertFails() {
        SkipUnlessAvailable();
        var a = Guid.CreateVersion7().ToString();
        await using (var inA = As(a)) await inA.InsertManyAsync([NewProject("old1"), NewProject("old2")], Ct);
        var duplicate = NewProject("new");

        await using (var session = As(a)) {
            IUnitOfWork unitOfWork = session;
            await using (var scope = await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct)) {
                await session.DeleteManyAsync(TenantProject.TenantRows, Ct);
                var insert = async () => await session.InsertManyAsync([duplicate, duplicate], Ct);
                await insert.Should().ThrowAsync<DbException>();
                // Disposed without a commit: the delete is rolled back with the failed insert.
            }
        }

        await using (var check = As(a))
            (await check.FindManyAsync(TenantProject.TenantRows, SqlOrderBy.Ascending(TenantProject.SqlColumns.Name), Ct))
                .Select(static p => p.Name).Should().Equal("old1", "old2");

        await using (var session = As(a)) {
            IUnitOfWork unitOfWork = session;
            await using var scope = await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, Ct);
            (await session.DeleteManyAsync(TenantProject.TenantRows, Ct)).Should().Be(2);
            (await session.InsertManyAsync([NewProject("new")], Ct)).Should().Be(1);
            await scope.CommitAsync(Ct);
        }

        await using var after = As(a);
        (await after.FindManyAsync(TenantProject.TenantRows, Ct)).Should().ContainSingle().Which.Name.Should().Be("new");
    }

    [Fact]
    public async Task AHandWrittenStatement_BindsTheTenantOfTheSession() {
        SkipUnlessAvailable();
        var name = "hand-" + Guid.CreateVersion7().ToString("N")[^10..];
        await using (var a = As(TenantA)) await a.InsertAsync(NewProject(name), Ct);
        await using (var b = As(TenantB)) await b.InsertAsync(NewProject(name), Ct);

        await using var session = As(TenantA);
        var rows = await session.QueryAsync<TenantProject>(
            $"SELECT id, tenant_id, name FROM tenant_projects WHERE name = {name} AND tenant_id = {session.TenantId<Guid>()}",
            Ct);

        rows.Should().ContainSingle().Which.TenantId.Should().Be(Guid.Parse(TenantA));
        var system = Tenant(null);
        using (system.SystemScope()) {
            var inSystem = () => NewSession(system).TenantId<Guid>();
            inSystem.Should().Throw<TenantScopeViolationException>();
        }
    }

    protected static TenantContext SystemScope() {
        var context = new TenantContext(new NoTenantResolver());
        context.SystemScope();
        return context;
    }

    private sealed class NoTenantResolver : ITenantResolver {
        public string? Resolve() => null;
    }
}

/// <summary>Spec 0042 on SQLite (a database file per test): the shared scenarios.</summary>
public sealed class SqliteTenantRowsTests : SqlTenantRowsTests, IDisposable {
    private readonly string _path = Path.Combine(
        Path.GetTempPath(), "elarion_sqlite_tenant_rows_" + Guid.CreateVersion7().ToString("N") + ".db");

    public SqliteTenantRowsTests() {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = Schema;
        command.ExecuteNonQuery();
    }

    protected override bool IsAvailable => true;

    protected override string SkipReason => "";

    private string ConnectionString => new SqliteConnectionStringBuilder { DataSource = _path, Pooling = false }.ConnectionString;

    private protected override SqlSession NewSession(ITenantContext? tenant) {
        return new SqlSession(new DataSourceSqlDatabase(new SqliteDataSource(ConnectionString)), tenant: tenant);
    }

    public void Dispose() {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-journal", "-wal", "-shm" })
            if (File.Exists(_path + suffix))
                File.Delete(_path + suffix);
    }
}
