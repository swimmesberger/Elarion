using AwesomeAssertions;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;
using Elarion.Hosting;
using Elarion.Migrations;
using Elarion.MultiTenancy;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Elarion.Tests.Infrastructure;
using Elarion.Tests.Migrations;
using Elarion.Tests.SqlMapping.BoundarySteps;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Xunit;

namespace Elarion.Tests.SqlMapping;

/// <summary>
/// <c>EnforceTenantRows()</c> behind a connection pooler in transaction mode (ADR-0321, Docker-gated): the pooler gives the
/// next transaction of another client the session a tenant was set in, so the framework refuses the connection before it
/// sets one, on every path that would, and leaves nothing behind. What holds on the server itself is
/// <see cref="PostgreSqlTenantRowPolicyTests"/>.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlTenantRowPoolerTests(PostgreSqlMigrationsFixture fixture)
    : IClassFixture<PostgreSqlMigrationsFixture>, IAsyncDisposable {
    private const string Refusal = "EnforceTenantRows() refuses this database connection*";

    private static readonly string TenantA = Guid.CreateVersion7().ToString();
    private static readonly string TenantB = Guid.CreateVersion7().ToString();

    // Roles belong to the server, which every test of the class shares: each test names its own.
    private readonly string _login = "tenant_pooled_" + Guid.CreateVersion7().ToString("N")[^10..];
    private readonly List<ServiceProvider> _providers = [];
    private TransactionPooler? _pooler;
    private string _server = "";
    private string _pooled = "";

    /// <summary>What sends the statement that leaves the tenant out.</summary>
    public enum Sender { Session, EfCore, EfCoreSync }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync() {
        foreach (var provider in _providers) await provider.DisposeAsync();
        if (_pooler is not null) await _pooler.DisposeAsync();
    }

    // Why the framework refuses: the policy reads what another client set.
    [Fact]
    public async Task ATenantOneClientSetsForItsSession_IsTheTenantOfTheNextClient() {
        await PooledAsync();
        await using var one = new NpgsqlConnection(_pooled);
        await one.OpenAsync(Ct);
        await using var next = new NpgsqlConnection(_pooled);
        await next.OpenAsync(Ct);
        (await RawAsync(next, "SELECT count(*) FROM tenant_projects")).Should().Be(0L);

        await RawAsync(one, $"SELECT set_config('elarion.tenant', '{TenantA}', false)");
        (await RawAsync(next, "SELECT count(*) FROM tenant_projects")).Should().Be(2L);

        await RawAsync(one, "SELECT set_config('elarion.tenant', '*', false)");
        (await RawAsync(next, "SELECT count(*) FROM tenant_projects")).Should().Be(3L);
    }

    [Theory]
    [InlineData(Sender.Session, false, false)]
    [InlineData(Sender.Session, false, true)]
    [InlineData(Sender.Session, true, false)]
    [InlineData(Sender.Session, true, true)]
    [InlineData(Sender.EfCore, false, false)]
    [InlineData(Sender.EfCore, false, true)]
    [InlineData(Sender.EfCore, true, false)]
    [InlineData(Sender.EfCore, true, true)]
    [InlineData(Sender.EfCoreSync, false, false)]
    [InlineData(Sender.EfCoreSync, false, true)]
    public async Task AStatementInATenantOrInTheSystemScope_IsRefused_AndLeavesNoTenantForTheNextClient(
        Sender sender, bool inTransaction, bool system) {
        var services = await PooledAsync();
        await using var next = new NpgsqlConnection(_pooled);
        await next.OpenAsync(Ct);

        await using (var scope = services.CreateAsyncScope()) {
            var tenant = scope.ServiceProvider.GetRequiredService<ITenantContext>();
            using var entered = system ? tenant.SystemScope() : tenant.Scope(TenantB);
            var send = async () => {
                await using var transaction = inTransaction
                    ? await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().BeginAsync(UnitOfWorkOptions.Default, Ct)
                    : null;
                await CountAsync(scope.ServiceProvider, sender);
            };

            await send.Should().ThrowAsync<InvalidOperationException>().WithMessage(Refusal);
            (await RawAsync(next, "SELECT count(*) FROM tenant_projects")).Should().Be(0L, "no tenant was set");
        }

        (await RawAsync(next, "SELECT count(*) FROM tenant_projects")).Should().Be(0L);
    }

    // The plan works in the system scope, and holds a lock of the session, which would stay behind as well.
    [Fact]
    public async Task Migrate_IsRefused_BeforeItLocksOrOpensThePolicy() {
        var services = await PooledAsync();
        await using var next = new NpgsqlConnection(_pooled);
        await next.OpenAsync(Ct);

        var migrate = () => services.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);

        await migrate.Should().ThrowAsync<InvalidOperationException>().WithMessage(Refusal);
        (await RawAsync(next, "SELECT count(*) FROM tenant_projects")).Should().Be(0L);
        (await RawAsync(next, "SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND database = " +
                              "(SELECT oid FROM pg_database WHERE datname = current_database())")).Should().Be(0L);
    }

    [Fact]
    public async Task TheHostSaysAtItsStart_ThatAPoolerStandsInBetween_AndNothingOnTheServerItself() {
        await PooledAsync();

        (await StartCheckAsync(_pooled)).Should().ContainSingle()
            .Which.Should().Match<(LogLevel Level, EventId Id, string Message)>(static entry =>
                entry.Level == LogLevel.Error && entry.Id.Name == "TenantRowsBehindPooler"
                                              && entry.Message.StartsWith("EnforceTenantRows() refuses"));
        (await StartCheckAsync(_server)).Should().BeEmpty();
    }

    private static async Task<object?> RawAsync(NpgsqlConnection connection, string sql) {
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync(Ct);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Elarion.Sql", "ELSQL068",
        Justification = "Deliberately without the tenant predicate: the policy is what scopes it.")]
    private static async Task<long> CountAsync(IServiceProvider scope, Sender sender) {
        return sender switch {
            Sender.EfCore => await scope.GetRequiredService<PooledDbContext>().Projects.LongCountAsync(Ct),
            Sender.EfCoreSync => scope.GetRequiredService<PooledDbContext>().Projects.LongCount(),
            _ => await scope.GetRequiredService<ISqlSession>().QueryValueAsync<long>($"SELECT count(*) FROM tenant_projects", Ct)
        };
    }

    private static async Task<List<(LogLevel, EventId, string)>> StartCheckAsync(string connectionString) {
        var logger = new CapturingLogger();
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        using var check = new TenantRowsLoginCheck(dataSource, logger);
        await check.StartAsync(Ct);
        await check.ExecuteTask!.WaitAsync(Ct);
        return logger.Entries;
    }

    // A database migrated and filled on the server itself, with two rows of tenant A and one of tenant B, and the services
    // of a host whose connection string leads to the pooler.
    private async Task<ServiceProvider> PooledAsync() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var owner = new NpgsqlConnectionStringBuilder(await fixture.CreateDatabaseAsync(Ct));
        await using (var connection = new NpgsqlConnection(owner.ConnectionString)) {
            await connection.OpenAsync(Ct);
            await RawAsync(connection, $"CREATE ROLE {_login} LOGIN PASSWORD 'tenant' NOSUPERUSER NOBYPASSRLS");
            await RawAsync(connection, $"GRANT ALL ON SCHEMA public TO {_login}");
        }

        _server = new NpgsqlConnectionStringBuilder(owner.ConnectionString) {
            Username = _login, Password = "tenant"
        }.ConnectionString;
        var direct = Compose(_server);
        await direct.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);
        foreach (var (tenant, name) in new[] { (TenantA, "a1"), (TenantA, "a2"), (TenantB, "b1") }) {
            await using var scope = direct.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<ITenantContext>().Scope(tenant);
            await scope.ServiceProvider.GetRequiredService<ISqlSession>()
                .InsertAsync(new TenantProject { Id = Guid.CreateVersion7(), Name = name }, Ct);
        }

        _pooler = new TransactionPooler(owner.Host!, owner.Port);
        // As such a pooler is used: nothing prepared on a session that is somebody else's next, and no reset of it.
        _pooled = new NpgsqlConnectionStringBuilder(_server) {
            Host = "127.0.0.1", Port = _pooler.Port, MaxAutoPrepare = 0, NoResetOnClose = true
        }.ConnectionString;
        return Compose(_pooled);
    }

    private ServiceProvider Compose(string connectionString) {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElarionPostgreSql(connectionString);
        services.AddPostgreSqlTenantRows();
        services.AddScoped<ITenantContext>(static _ => new TenantContext(new NoTenantResolver()));
        services.AddElarionDbContext<PooledDbContext>(static (options, connection) => options.UseNpgsql(connection));
        services.AddElarionMigrations(options => {
            options.ApplyOnStartup = false;
            options.AddCodeMigrations(new ApplicationStep("1", SqlTenantRowsTests.Schema));
        });
        var provider = services.BuildServiceProvider();
        _providers.Add(provider);
        return provider;
    }

    // The table of TenantProject as an EF Core model, without the tenant predicate: the policy is what scopes it.
    private sealed class PooledDbContext(DbContextOptions<PooledDbContext> options) : DbContext(options) {
        public DbSet<PooledProject> Projects => Set<PooledProject>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) {
            modelBuilder.Entity<PooledProject>(project => {
                project.ToTable("tenant_projects");
                project.HasKey(static row => row.Id);
                project.Property(static row => row.Id).HasColumnName("id");
            });
        }
    }

    private sealed class PooledProject {
        public Guid Id { get; set; }
    }

    private sealed class NoTenantResolver : ITenantResolver {
        public string? Resolve() => null;
    }

    private sealed class CapturingLogger : ILogger<TenantRowsLoginCheck> {
        public List<(LogLevel, EventId, string)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) {
            Entries.Add((logLevel, eventId, formatter(state, exception)));
        }
    }
}

/// <summary>
/// The start check of <c>EnforceTenantRows()</c> (ADR-0321): Npgsql's multiplexing runs each statement in any session, as a
/// pooler in transaction mode does.
/// </summary>
public sealed class TenantRowsMultiplexingTests {
    [Theory]
    [InlineData("Host=localhost;Database=shop;Multiplexing=true", true)]
    [InlineData("Host=localhost;Database=shop", false)]
    [InlineData(null, false)]
    public void Multiplexing_StopsTheHost(string? connectionString, bool refused) {
        var host = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        var elarion = new ElarionBuilder(host.Services, host.Configuration, host.Environment);
        elarion.UsePostgreSql(connectionString).EnforceTenantRows();
        using var services = host.Services.BuildServiceProvider();

        var gaps = elarion.StartChecks.Select(check => check(services)).OfType<string>().ToList();

        if (refused) gaps.Should().ContainSingle().Which.Should().Contain("EnforceTenantRows").And.Contain("Multiplexing");
        else gaps.Should().BeEmpty();
    }
}
