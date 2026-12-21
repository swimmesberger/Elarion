using AwesomeAssertions;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Migrations;
using Elarion.MultiTenancy;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Elarion.Tests.Migrations;
using Elarion.Tests.SqlMapping.BoundarySteps;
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

    private async Task<ServiceProvider> MigratedAsync() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        _ownerConnectionString = await fixture.CreateDatabaseAsync(Ct);
        await ExecuteAsync(_ownerConnectionString,
            $"""
             CREATE ROLE {_login} LOGIN PASSWORD 'tenant' NOSUPERUSER NOBYPASSRLS;
             GRANT ALL ON SCHEMA public TO {_login};
             """);
        _appConnectionString = new NpgsqlConnectionStringBuilder(_ownerConnectionString) {
            Username = _login, Password = "tenant"
        }.ConnectionString;

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSql(_appConnectionString);
        services.AddPostgreSqlTenantRows();
        services.AddScoped<ITenantContext>(static _ => new TenantContext(new NoTenantResolver()));
        services.AddElarionMigrations(options => {
            options.ApplyOnStartup = false;
            options.AddCodeMigrations(new ApplicationStep("1", SqlTenantRowsTests.Schema));
        });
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
