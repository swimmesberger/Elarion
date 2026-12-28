using AwesomeAssertions;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Migrations;
using Elarion.MultiTenancy;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Elarion.Tests.Migrations;
using Elarion.Tests.SqlMapping.BoundarySteps;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>
/// Spec 0042 with <c>EnforceTenantRows()</c> (ADR-0190, Docker-gated): <c>db migrate</c> gives every tenant-scoped table
/// forced row-level security and the policy <c>elarion_tenant_rows</c>, the SQL session sets the tenant on its
/// connection, so a hand-written statement without the tenant predicate sees the tenant's rows only, a raw connection
/// sees none, and a row written for another tenant is refused. The application connects with a login that is no
/// superuser, as the policy needs.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlTenantRowPolicyTests(PostgreSqlMigrationsFixture fixture)
    : IClassFixture<PostgreSqlMigrationsFixture>, IAsyncDisposable {
    private const string InsufficientPrivilege = "42501";

    private static readonly string TenantA = Guid.CreateVersion7().ToString();
    private static readonly string TenantB = Guid.CreateVersion7().ToString();

    // Roles belong to the server, which every test of the class shares: each test names its own.
    private readonly string _login = "tenant_app_" + Guid.CreateVersion7().ToString("N")[^10..];
    private readonly List<ServiceProvider> _providers = [];
    private string? _appConnectionString;
    private string? _ownerConnectionString;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync() {
        foreach (var provider in _providers) await provider.DisposeAsync();
    }

    [Fact]
    public async Task Migrate_GivesEveryTenantScopedTableForcedRowSecurityAndThePolicy() {
        await MigratedAsync();

        foreach (var table in new[] { "tenant_projects", "tenant_tasks", "tenant_labels" }) {
            (await ScalarAsync(_ownerConnectionString!,
                    $"SELECT relrowsecurity AND relforcerowsecurity FROM pg_class WHERE oid = '{table}'::regclass"))
                .Should().Be(true);
            (await ScalarAsync(_ownerConnectionString!,
                    $"SELECT count(*) FROM pg_policy WHERE polrelid = '{table}'::regclass AND polname = 'elarion_tenant_rows'"))
                .Should().Be(1L);
        }
    }

    // Spec 0106, FR-017: the plan's own change to a table the application uses waits in short runs, as a step does.
    [Fact]
    public async Task Migrate_WaitsInRuns_ForATableTheApplicationHolds_ToGiveItItsPolicy() {
        var services = await MigratedAsync();
        await ExecuteAsync(_ownerConnectionString!, "COMMENT ON POLICY elarion_tenant_rows ON tenant_projects IS 'older'");
        await using var application = new NpgsqlConnection(_ownerConnectionString!);
        await application.OpenAsync(Ct);
        await using var transaction = await application.BeginTransactionAsync(Ct);
        await using (var read = new NpgsqlCommand("SELECT count(*) FROM tenant_projects", application, transaction))
            await read.ExecuteScalarAsync(Ct);
        var clock = new PauseClock(pause => pause == 2 ? transaction.CommitAsync(Ct) : Task.CompletedTask);
        var options = services.GetRequiredService<MigrationRunnerFactory>().Options;
        options.StepLockTimeout = TimeSpan.FromMilliseconds(150);
        options.Time = clock;

        await services.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);

        clock.Failure.Should().BeNull();
        clock.Pauses.Should().HaveCount(2);
        (await ScalarAsync(_ownerConnectionString!,
                "SELECT obj_description(oid, 'pg_policy') <> 'older' FROM pg_policy WHERE polrelid = 'tenant_projects'::regclass"))
            .Should().Be(true);
    }

    [Fact]
    public async Task AHandWrittenStatementWithoutThePredicate_SeesTheTenantsRowsOnly_AndARawConnectionNone() {
        var services = await MigratedAsync();
        await InsertAsync(services, TenantA, "a1");
        await InsertAsync(services, TenantA, "a2");
        await InsertAsync(services, TenantB, "b1");

        (await CountAsync(services, TenantA)).Should().Be(2L);
        (await CountAsync(services, TenantB)).Should().Be(1L);
        (await CountAsync(services, null, system: true)).Should().Be(3L);

        // Past the session, on a connection of the same login: no tenant set, no row.
        (await ScalarAsync(_appConnectionString!, "SELECT count(*) FROM tenant_projects")).Should().Be(0L);
    }

    [Fact]
    public async Task TheTenantRows_UnderThePolicy_AreReadAndDeletedInTheTenantOnly() {
        var services = await MigratedAsync();
        await InsertAsync(services, TenantA, "a1");
        await InsertAsync(services, TenantA, "a2");
        await InsertAsync(services, TenantB, "b1");

        await using (var scope = services.CreateAsyncScope()) {
            scope.ServiceProvider.GetRequiredService<ITenantContext>().Scope(TenantA);
            var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
            (await session.FindManyAsync(TenantProject.TenantRows, Ct)).Should().HaveCount(2);
            (await session.DeleteManyAsync(TenantProject.TenantRows, Ct)).Should().Be(2);
        }

        (await CountAsync(services, TenantA)).Should().Be(0L);
        (await CountAsync(services, TenantB)).Should().Be(1L);
    }

    // Spec 0103, FR-020: a batch runs on the session's connection, under the tenant the session sets on it.
    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Elarion.Sql", "ELSQL068",
        Justification = "The statements leave the tenant out so that only the policy can keep them in it.")]
    public async Task ABatch_SeesAndWritesTheRowsOfItsTenantOnly() {
        var services = await MigratedAsync();
        await InsertAsync(services, TenantA, "a1");
        await InsertAsync(services, TenantB, "b1");

        foreach (var (tenant, other) in new[] { (TenantA, TenantB), (TenantB, TenantA) }) {
            await using var scope = services.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<ITenantContext>().Scope(tenant);
            var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
            var batch = session.CreateBatch();
            var before = batch.QueryValue<long>($"SELECT count(*) FROM tenant_projects");
            var changed = batch.Execute($"UPDATE tenant_projects SET name = 'changed'");
            var tenants = batch.QueryValues<Guid>($"SELECT tenant_id FROM tenant_projects");
            await batch.RunAsync(Ct);

            before.Value.Should().Be(1);
            changed.Value.Should().Be(1);
            tenants.Value.Should().Equal(Guid.Parse(tenant));

            var foreign = session.CreateBatch();
            foreign.QueryValue<int>($"SELECT 1");
            var write = foreign.Execute(
                $"INSERT INTO tenant_projects (id, tenant_id, name) VALUES ({Guid.CreateVersion7()}, {Guid.Parse(other)}, 'b')");
            var run = () => foreign.RunAsync(Ct);
            (await run.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(InsufficientPrivilege);
            foreign.Failed.Should().BeSameAs(write);
        }
    }

    [Fact]
    public async Task ARowWrittenPastTheGeneratedStatementsForAnotherTenant_IsRefused() {
        var services = await MigratedAsync();
        await using var scope = services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ITenantContext>().Scope(TenantA);
        var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();

        var write = () => session.ExecuteAsync(
            $"INSERT INTO tenant_projects (id, tenant_id, name) VALUES ({Guid.CreateVersion7()}, {Guid.Parse(TenantB)}, 'b')",
            Ct);

        (await write.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(InsufficientPrivilege);
    }

    [Fact]
    public async Task CopyIn_UnderTheForcedPolicy_WritesTheTenantsRows_AndRefusesARowOfAnother() {
        var services = await MigratedAsync();
        // The login the session connects with is held to the policy: the case PostgreSQL refuses COPY FROM for.
        (await ScalarAsync(_appConnectionString!, "SELECT row_security_active('tenant_projects'::regclass)"))
            .Should().Be(true);
        var rows = Enumerable.Range(0, 3)
            .Select(i => new TenantProject { Id = Guid.CreateVersion7(), Name = "copy" + i })
            .ToArray();

        await using (var scope = services.CreateAsyncScope()) {
            scope.ServiceProvider.GetRequiredService<ITenantContext>().Scope(TenantA);
            var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
            (await session.CopyInAsync(rows, Ct)).Should().Be(3);
        }

        (await CountAsync(services, TenantA)).Should().Be(3L);
        (await CountAsync(services, TenantB)).Should().Be(0L);

        await using (var scope = services.CreateAsyncScope()) {
            scope.ServiceProvider.GetRequiredService<ITenantContext>().Scope(TenantA);
            var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
            var foreign = new TenantProject {
                Id = Guid.CreateVersion7(), Name = "foreign", TenantId = Guid.Parse(TenantB)
            };
            var copy = async () => await session.CopyInAsync([foreign], Ct);
            await copy.Should().ThrowAsync<TenantScopeViolationException>();
        }

        (await CountAsync(services, null, system: true)).Should().Be(3L);
    }

    // Spec 0140, FR-012: upserts of a list, a stream and a clause under the policy.
    [Fact]
    public async Task UpsertsOfManyRows_UnderTheForcedPolicy_WriteTheTenantsRowsOnly() {
        var services = await MigratedAsync();
        var rows = Enumerable.Range(0, 3)
            .Select(i => new TenantProject { Id = Guid.CreateVersion7(), Name = "row" + i })
            .ToArray();

        await using (var scope = services.CreateAsyncScope()) {
            scope.ServiceProvider.GetRequiredService<ITenantContext>().Scope(TenantA);
            var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
            (await session.CopyInAsync(rows[..2], Ct)).Should().Be(2);
            (await session.UpsertManyAsync(rows, Ct)).Should().Be(3);
            (await session.UpsertManyAsync(rows.ToAsyncEnumerable(), Ct)).Should().Be(3);
            (await session.UpsertManyAsync(rows, $"""
                 ON CONFLICT (id) DO UPDATE SET name = EXCLUDED.name
                 WHERE {TenantProject.Table}.tenant_id = EXCLUDED.tenant_id
                 """, Ct)).Should().Be(3);
            var foreign = new TenantProject { Id = Guid.CreateVersion7(), Name = "foreign", TenantId = Guid.Parse(TenantB) };
            var refused = async () => await session.UpsertManyAsync(new[] { foreign }.ToAsyncEnumerable(), Ct);
            await refused.Should().ThrowAsync<TenantScopeViolationException>();
        }

        await using (var scope = services.CreateAsyncScope()) {
            scope.ServiceProvider.GetRequiredService<ITenantContext>().Scope(TenantB);
            var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
            // The policy hides A's rows, and refuses to update them.
            var upsert = async () => await session.UpsertManyAsync(rows.Select(row => row with { Name = "b" }), Ct);
            (await upsert.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(InsufficientPrivilege);
        }

        (await CountAsync(services, TenantA)).Should().Be(3L);
        (await CountAsync(services, null, system: true)).Should().Be(3L);
    }

    // Spec 0091, FR-017, FR-019 and FR-042.
    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Elarion.Sql", "ELSQL068",
        Justification = "The statements leave the tenant out so that only the policy can keep them in it.")]
    public async Task AnInsertFromAQuery_ACopiedStream_AndAReadInBatches_UnderTheForcedPolicy_StayInTheTenant() {
        var services = await MigratedAsync();
        await InsertAsync(services, TenantB, "b1");
        await using var scope = services.CreateAsyncScope();
        var tenant = scope.ServiceProvider.GetRequiredService<ITenantContext>();
        var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
        var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        using (tenant.Scope(TenantA)) {
            (await session.CopyInAsync(Streamed(3), Ct)).Should().Be(3);
            (await session.InsertFromAsync<TenantProject>(
                $"SELECT gen_random_uuid() AS id, name || ' again' AS name FROM tenant_projects", Ct)).Should().Be(3);

            await using var transaction = await uow.BeginAsync(UnitOfWorkOptions.Default, Ct);
            var read = new List<TenantProject>();
            await foreach (var batch in session.QueryBatchesAsync<TenantProject>(
                               $"SELECT id, tenant_id, name FROM tenant_projects", 4, Ct)) {
                read.AddRange(batch);
                // The body works for another tenant: the next batch is fetched in the enumeration's own again.
                using (tenant.Scope(TenantB)) (await UnscopedCountAsync(session)).Should().Be(1);
            }

            read.Should().HaveCount(6).And.OnlyContain(static row => row.TenantId == Guid.Parse(TenantA));
        }

        (await CountAsync(services, TenantB)).Should().Be(1L);

        static async IAsyncEnumerable<TenantProject> Streamed(int count) {
            for (var i = 0; i < count; i++) {
                await Task.Yield();
                yield return new TenantProject { Id = Guid.CreateVersion7(), Name = "stream" + i };
            }
        }
    }

    [Fact]
    public async Task CopyIn_UnderTheForcedPolicy_JoinsTheSessionsTransaction_TwiceInOne_AndGoesWithItsRollback() {
        var services = await MigratedAsync();
        await using var scope = services.CreateAsyncScope();
        var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
        var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        using (scope.ServiceProvider.GetRequiredService<ITenantContext>().Scope(TenantA)) {
            await using (var transaction = await uow.BeginAsync(UnitOfWorkOptions.Default, Ct)) {
                // The staging table is dropped after each copy: a second copy in the transaction stages again.
                (await session.CopyInAsync(Projects("first", 2), Ct)).Should().Be(2);
                (await session.CopyInAsync(Projects("second", 3), Ct)).Should().Be(3);
                await transaction.CommitAsync(Ct);
            }

            await using (await uow.BeginAsync(UnitOfWorkOptions.Default, Ct))
                (await session.CopyInAsync(Projects("rolled back", 4), Ct)).Should().Be(4);
        }

        (await CountAsync(services, TenantA)).Should().Be(5L);

        static TenantProject[] Projects(string name, int count) {
            return [.. Enumerable.Range(0, count).Select(i => new TenantProject { Id = Guid.CreateVersion7(), Name = name + i })];
        }
    }

    [Fact]
    public async Task CopyIn_OfARecordNotScoped_UnderTheApplicationsPolicy_AnswersTheRowsATriggerKept() {
        var services = await MigratedAsync();
        await CreateCopiesUnderAPolicyAsync();
        WriteCopy[] rows = [Copy("kept 1"), Copy("skipped 1"), Copy("kept 2"), Copy("skipped 2")];

        await using var scope = services.CreateAsyncScope();
        var written = await scope.ServiceProvider.GetRequiredService<ISqlSession>().CopyInAsync(rows, Ct);

        // As a direct COPY answers: the rows stored, not the rows sent; the trigger skipped two.
        written.Should().Be(2);
        (await ScalarAsync(_appConnectionString!, "SELECT count(*) FROM write_copies WHERE name LIKE 'kept%'"))
            .Should().Be(2L);
        // The column the copy leaves out gets the table's default through the move.
        (await ScalarAsync(_appConnectionString!, "SELECT bool_and(source = 'db') FROM write_copies")).Should().Be(true);
    }

    [Fact]
    public async Task CopyIn_OfARecordNotScoped_WithARowThePolicyRefuses_FailsAndStoresNothing_WithOrWithoutAUnitOfWork() {
        var services = await MigratedAsync();
        await CreateCopiesUnderAPolicyAsync();

        await using (var scope = services.CreateAsyncScope()) {
            var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
            var alone = () => session.CopyInAsync([Copy("allowed alone"), Copy("refused alone")], Ct);
            (await alone.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(InsufficientPrivilege);
            // The copy's own transaction rolled back, and the session goes on.
            (await session.CopyInAsync([Copy("allowed after")], Ct)).Should().Be(1);
        }

        await using (var scope = services.CreateAsyncScope()) {
            var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
            var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            await using (await uow.BeginAsync(UnitOfWorkOptions.Default, Ct)) {
                var inside = () => session.CopyInAsync([Copy("allowed inside"), Copy("refused inside")], Ct);
                (await inside.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(InsufficientPrivilege);
            }
        }

        (await ScalarAsync(_appConnectionString!, "SELECT string_agg(name, ',') FROM write_copies"))
            .Should().Be("allowed after");
    }

    // A record without [SqlTenantScoped] on a table whose row-level security is the application's own: forced, with a
    // policy that refuses a name, and a trigger that skips another.
    private async Task CreateCopiesUnderAPolicyAsync() {
        await ExecuteAsync(_ownerConnectionString!,
            $"""
             SET ROLE {_login};
             CREATE TABLE write_copies (id uuid PRIMARY KEY, name text NOT NULL, source text NOT NULL DEFAULT 'db');
             ALTER TABLE write_copies ENABLE ROW LEVEL SECURITY;
             ALTER TABLE write_copies FORCE ROW LEVEL SECURITY;
             CREATE POLICY copies_allowed ON write_copies USING (true) WITH CHECK (name NOT LIKE 'refused%');
             CREATE FUNCTION skip_skipped() RETURNS trigger LANGUAGE plpgsql AS $$
                 BEGIN IF NEW.name LIKE 'skipped%' THEN RETURN NULL; END IF; RETURN NEW; END $$;
             CREATE TRIGGER copies_skip BEFORE INSERT ON write_copies FOR EACH ROW EXECUTE FUNCTION skip_skipped();
             """);
    }

    private static WriteCopy Copy(string name) {
        return new WriteCopy { Id = Guid.CreateVersion7(), Name = name };
    }

    [Fact]
    public async Task TheTenantSetting_FollowsTheScope_AcrossTransactionsAndARollback() {
        var services = await MigratedAsync();
        await InsertAsync(services, TenantA, "a");
        await InsertAsync(services, TenantB, "b");

        await using var scope = services.CreateAsyncScope();
        var tenant = scope.ServiceProvider.GetRequiredService<ITenantContext>();
        var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
        var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        using (tenant.Scope(TenantA)) {
            await using (await uow.BeginAsync(UnitOfWorkOptions.Default, Ct)) {
                (await UnscopedCountAsync(session)).Should().Be(1L);
                // Rolled back: the setting the transaction made goes with it, and the session sets it again.
            }

            (await UnscopedCountAsync(session)).Should().Be(1L);
        }

        using (tenant.Scope(TenantB)) {
            await using var transaction = await uow.BeginAsync(UnitOfWorkOptions.Default, Ct);
            (await UnscopedCountAsync(session)).Should().Be(1L);
            (await session.QueryAsync<TenantProject>(
                    $"SELECT id, tenant_id, name FROM tenant_projects WHERE tenant_id = {session.TenantId<Guid>()}", Ct))
                .Should().ContainSingle().Which.Name.Should().Be("b");
            await transaction.CommitAsync(Ct);
        }
    }

    // ADR-0294: a tenant entered inside the system scope sees its own rows, and the system scope every row again, in one
    // transaction, after a savepoint that rolled back, and for the generated statement that refuses the system scope.
    [Fact]
    public async Task TheTenantSetting_FollowsATenantEnteredInsideTheSystemScope() {
        var services = await MigratedAsync();
        await InsertAsync(services, TenantA, "a");
        await InsertAsync(services, TenantB, "b");

        await using var scope = services.CreateAsyncScope();
        var tenant = scope.ServiceProvider.GetRequiredService<ITenantContext>();
        var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
        var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        using var system = tenant.SystemScope();
        await using var transaction = await uow.BeginAsync(UnitOfWorkOptions.Default, Ct);
        (await UnscopedCountAsync(session)).Should().Be(2L);

        using (tenant.Scope(TenantA)) {
            (await UnscopedCountAsync(session)).Should().Be(1L);
            await using (await uow.BeginAsync(UnitOfWorkOptions.Default, Ct)) {
                await InsertAsync(services, TenantB, "b2");
                using (tenant.Scope(TenantB)) (await UnscopedCountAsync(session)).Should().Be(2L);
                // Not committed: the savepoint takes the setting back with it.
            }

            (await session.FindManyAsync(TenantProject.TenantRows, cancellationToken: Ct))
                .Should().ContainSingle().Which.Name.Should().Be("a");
        }

        (await UnscopedCountAsync(session)).Should().Be(3L);
        await transaction.CommitAsync(Ct);
    }

    // ADR-0294: EF Core saves behind a savepoint of its own. A save that fails goes back to it, and the tenant that was set
    // for the save is not taken back to the system scope's with it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheTenantSetting_StaysAfterAnEfCoreSaveThatFailed_InATenantInsideTheSystemScope(bool async) {
        var services = await MigratedAsync(static services =>
            services.AddElarionDbContext<TenantRowsDbContext>(static (options, connection) => options.UseNpgsql(connection)));
        await InsertAsync(services, TenantA, "a");
        await InsertAsync(services, TenantB, "b");

        await using var scope = services.CreateAsyncScope();
        var tenant = scope.ServiceProvider.GetRequiredService<ITenantContext>();
        var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
        var context = scope.ServiceProvider.GetRequiredService<TenantRowsDbContext>();
        using var system = tenant.SystemScope();
        await using var transaction =
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, Ct);
        (await UnscopedCountAsync(session)).Should().Be(2L);

        using (tenant.Scope(TenantA)) {
            // Another tenant's row, which the policy refuses.
            context.Projects.Add(new EfTenantProject { Id = Guid.CreateVersion7(), TenantId = Guid.Parse(TenantB), Name = "x" });
            var save = async () => async ? await context.SaveChangesAsync(Ct) : context.SaveChanges();
            await save.Should().ThrowAsync<DbUpdateException>();
            context.ChangeTracker.Clear();

            (await UnscopedCountAsync(session)).Should().Be(1L);
        }

        (await UnscopedCountAsync(session)).Should().Be(2L);
    }

    // Spec 0089, FR-020: a context opens the session's connection itself outside a transaction, and its command still
    // carries the tenant's setting, on a host without module roles.
    [Fact]
    public async Task AnEfCoreQueryOutsideATransaction_SeesTheTenantsRows_WithoutModuleRoles() {
        var services = await MigratedAsync(static services =>
            services.AddElarionDbContext<TenantRowsDbContext>(static (options, connection) => options.UseNpgsql(connection)));
        await InsertAsync(services, TenantA, "a1");
        await InsertAsync(services, TenantA, "a2");
        await InsertAsync(services, TenantB, "b1");

        await using (var scope = services.CreateAsyncScope()) {
            scope.ServiceProvider.GetRequiredService<ITenantContext>().Scope(TenantA);
            var context = scope.ServiceProvider.GetRequiredService<TenantRowsDbContext>();

            (await context.Projects.Select(static project => project.Name).ToListAsync(Ct))
                .Should().BeEquivalentTo("a1", "a2");
        }

        await using (var scope = services.CreateAsyncScope()) {
            scope.ServiceProvider.GetRequiredService<ITenantContext>().Scope(TenantB);
            var context = scope.ServiceProvider.GetRequiredService<TenantRowsDbContext>();

            (await context.Projects.CountAsync(Ct)).Should().Be(1);
        }
    }

    // Spec 0089, FR-020: the same with UseModuleRoles(), where the application's stream migrates under the application
    // role, which owns the table, and the host serves as the login, which inherits it.
    [Fact]
    public async Task AnEfCoreQueryOutsideATransaction_SeesTheTenantsRows_WithModuleRoles() {
        var services = await MigratedAsync(static services =>
                services.AddElarionDbContext<TenantRowsDbContext>(static (options, connection) => options.UseNpgsql(connection)),
            moduleRoles: true);
        (await ScalarAsync(_ownerConnectionString!,
                "SELECT pg_get_userbyid(relowner) FROM pg_class WHERE oid = 'tenant_projects'::regclass"))
            .Should().Be(_login + "$app", "the application's stream migrated under the application role");
        await InsertAsync(services, TenantA, "a1");
        await InsertAsync(services, TenantA, "a2");
        await InsertAsync(services, TenantB, "b1");

        await using (var scope = services.CreateAsyncScope()) {
            scope.ServiceProvider.GetRequiredService<ITenantContext>().Scope(TenantA);
            var context = scope.ServiceProvider.GetRequiredService<TenantRowsDbContext>();

            (await context.Projects.Select(static project => project.Name).ToListAsync(Ct))
                .Should().BeEquivalentTo("a1", "a2");
        }

        await using (var scope = services.CreateAsyncScope()) {
            scope.ServiceProvider.GetRequiredService<ITenantContext>().Scope(TenantB);
            var context = scope.ServiceProvider.GetRequiredService<TenantRowsDbContext>();

            (await context.Projects.CountAsync(Ct)).Should().Be(1);
        }
    }

    [Fact]
    public async Task AnEfCoreCommandInAUnitOfWork_WritesAndReadsInTheTenant() {
        var services = await MigratedAsync(static services =>
            services.AddElarionDbContext<TenantRowsDbContext>(static (options, connection) => options.UseNpgsql(connection)));
        await InsertAsync(services, TenantA, "a1");
        await InsertAsync(services, TenantB, "b1");

        await using (var scope = services.CreateAsyncScope()) {
            scope.ServiceProvider.GetRequiredService<ITenantContext>().Scope(TenantA);
            var context = scope.ServiceProvider.GetRequiredService<TenantRowsDbContext>();
            await using var transaction =
                await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, Ct);
            context.Projects.Add(new EfTenantProject { Id = Guid.CreateVersion7(), TenantId = Guid.Parse(TenantA), Name = "a2" });
            await context.SaveChangesAsync(Ct);
            (await context.Projects.CountAsync(Ct)).Should().Be(2);
            await transaction.CommitAsync(Ct);
        }

        (await CountAsync(services, TenantA)).Should().Be(2L);
        (await CountAsync(services, TenantB)).Should().Be(1L);
    }

    // The session's own statement leaves the connection open with the first tenant set: an EF Core command after the
    // scope changed runs in the second tenant, outside a transaction and inside one.
    [Fact]
    public async Task AnEfCoreCommand_AfterTheTenantScopeChanged_RunsInTheNewTenant() {
        var services = await MigratedAsync(static services =>
            services.AddElarionDbContext<TenantRowsDbContext>(static (options, connection) => options.UseNpgsql(connection)));
        await InsertAsync(services, TenantA, "a1");
        await InsertAsync(services, TenantA, "a2");
        await InsertAsync(services, TenantB, "b1");

        await using var scope = services.CreateAsyncScope();
        var tenant = scope.ServiceProvider.GetRequiredService<ITenantContext>();
        var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
        var context = scope.ServiceProvider.GetRequiredService<TenantRowsDbContext>();
        using (tenant.Scope(TenantA)) (await UnscopedCountAsync(session)).Should().Be(2L);

        using (tenant.Scope(TenantB)) (await context.Projects.CountAsync(Ct)).Should().Be(1);

        await using var transaction =
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, Ct);
        using (tenant.Scope(TenantA)) (await context.Projects.CountAsync(Ct)).Should().Be(2);
        using (tenant.Scope(TenantB)) (await context.Projects.CountAsync(Ct)).Should().Be(1);
    }

    [Fact]
    public async Task Migrate_TakesThePolicyOffATableNoRecordScopes_AndLeavesTheOthersAlone() {
        var services = await MigratedAsync();
        await ExecuteAsync(_ownerConnectionString!,
            $"""
             SET ROLE {_login};
             CREATE TABLE tenant_strays (id int PRIMARY KEY, tenant_id uuid NOT NULL);
             ALTER TABLE tenant_strays ENABLE ROW LEVEL SECURITY;
             CREATE POLICY elarion_tenant_rows ON tenant_strays USING (false);
             """);
        var before = await ScalarAsync(_ownerConnectionString!,
            "SELECT obj_description(oid, 'pg_policy') FROM pg_policy WHERE polrelid = 'tenant_projects'::regclass");

        await services.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);

        (await ScalarAsync(_ownerConnectionString!,
                "SELECT count(*) FROM pg_policy WHERE polrelid = 'tenant_strays'::regclass")).Should().Be(0L);
        (await ScalarAsync(_ownerConnectionString!,
                "SELECT relrowsecurity FROM pg_class WHERE oid = 'tenant_strays'::regclass")).Should().Be(false);
        (await ScalarAsync(_ownerConnectionString!,
                "SELECT obj_description(oid, 'pg_policy') FROM pg_policy WHERE polrelid = 'tenant_projects'::regclass"))
            .Should().Be(before);
    }

    [Fact]
    public async Task ASuperuserLogin_IsWarnedAbout_AndTheLoginOfTheTestsIsNot() {
        await MigratedAsync();

        (await LoginCheckAsync(_ownerConnectionString!)).Should().ContainSingle()
            .Which.Should().Match<(LogLevel Level, EventId Id, string Message)>(entry =>
                entry.Level == LogLevel.Warning && entry.Id.Name == "TenantRowsLoginSkipsPolicies");
        (await LoginCheckAsync(_appConnectionString!)).Should().BeEmpty();
    }

    // With moduleRoles, the login may create roles and owns the database, so it may grant its schema to the roles it
    // creates; the roles are named after it, which each test names its own.
    private async Task<ServiceProvider> MigratedAsync(Action<IServiceCollection>? configure = null,
        bool moduleRoles = false) {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        _ownerConnectionString = await fixture.CreateDatabaseAsync(Ct);
        await ExecuteAsync(_ownerConnectionString,
            $"""
             CREATE ROLE {_login} LOGIN PASSWORD 'tenant' NOSUPERUSER NOBYPASSRLS{(moduleRoles ? " CREATEROLE" : "")};
             GRANT ALL ON SCHEMA public TO {_login};
             """);
        if (moduleRoles)
            await ExecuteAsync(_ownerConnectionString,
                $"ALTER DATABASE \"{new NpgsqlConnectionStringBuilder(_ownerConnectionString).Database}\" OWNER TO {_login}");
        _appConnectionString = new NpgsqlConnectionStringBuilder(_ownerConnectionString) {
            Username = _login, Password = "tenant"
        }.ConnectionString;

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSql(_appConnectionString);
        services.AddPostgreSqlTenantRows();
        if (moduleRoles) services.AddPostgreSqlModuleRoles(new PostgreSqlModuleRoleOptions());
        services.AddScoped<ITenantContext>(static _ => new TenantContext(new NoTenantResolver()));
        services.AddElarionMigrations(options => {
            options.ApplyOnStartup = false;
            options.AddCodeMigrations(new ApplicationStep("1", SqlTenantRowsTests.Schema));
        });
        configure?.Invoke(services);
        var provider = services.BuildServiceProvider();
        _providers.Add(provider);
        await provider.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);
        return provider;
    }

    private static async Task InsertAsync(IServiceProvider services, string tenantId, string name) {
        await using var scope = services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ITenantContext>().Scope(tenantId);
        var session = scope.ServiceProvider.GetRequiredService<ISqlSession>();
        await session.InsertAsync(new TenantProject { Id = Guid.CreateVersion7(), Name = name }, Ct);
    }

    private static async Task<long> CountAsync(IServiceProvider services, string? tenantId, bool system = false) {
        await using var scope = services.CreateAsyncScope();
        var tenant = scope.ServiceProvider.GetRequiredService<ITenantContext>();
        using var entered = system ? tenant.SystemScope() : tenant.Scope(tenantId!);
        return await UnscopedCountAsync(scope.ServiceProvider.GetRequiredService<ISqlSession>());
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Elarion.Sql", "ELSQL068",
        Justification = "Deliberately without the tenant predicate: the policy is what scopes it.")]
    private static async Task<long> UnscopedCountAsync(ISqlSession session) {
        return await session.QueryValueAsync<long>($"SELECT count(*) FROM tenant_projects", Ct);
    }

    private async Task<List<(LogLevel, EventId, string)>> LoginCheckAsync(string connectionString) {
        var entries = new List<(LogLevel, EventId, string)>();
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        var check = new TenantRowsLoginCheck(dataSource, new CapturingLogger(entries));
        await check.StartAsync(Ct);
        await check.ExecuteTask!.WaitAsync(Ct);
        await check.StopAsync(Ct);
        return entries;
    }

    private static async Task<object?> ScalarAsync(string connectionString, string sql) {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync(Ct);
    }

    private static async Task ExecuteAsync(string connectionString, string sql) {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    // The table of TenantProject as an EF Core model, without the tenant predicate: the policy is what scopes it.
    private sealed class TenantRowsDbContext(DbContextOptions<TenantRowsDbContext> options) : DbContext(options) {
        public DbSet<EfTenantProject> Projects => Set<EfTenantProject>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) {
            modelBuilder.Entity<EfTenantProject>(project => {
                project.ToTable("tenant_projects");
                project.HasKey(static row => row.Id);
                project.Property(static row => row.Id).HasColumnName("id");
                project.Property(static row => row.TenantId).HasColumnName("tenant_id");
                project.Property(static row => row.Name).HasColumnName("name");
            });
        }
    }

    private sealed class EfTenantProject {
        public Guid Id { get; set; }

        public Guid TenantId { get; set; }

        public string Name { get; set; } = "";
    }

    private sealed class NoTenantResolver : ITenantResolver {
        public string? Resolve() => null;
    }

    private sealed class CapturingLogger(List<(LogLevel, EventId, string)> entries) : ILogger<TenantRowsLoginCheck> {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) {
            lock (entries) entries.Add((logLevel, eventId, formatter(state, exception)));
        }
    }
}
