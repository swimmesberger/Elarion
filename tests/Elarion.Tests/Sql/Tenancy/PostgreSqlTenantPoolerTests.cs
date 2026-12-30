using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using AwesomeAssertions;
using Elarion.Abstractions.Hosting;
using Elarion.Hosting;
using Elarion.Sql;
using Elarion.Sql.PostgreSql;
using Elarion.Sql.Tenancy;
using Elarion.Tests.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Xunit;

namespace Elarion.Tests.SqlTenancy;

/// <summary>
/// A pooler in transaction mode in front of the tenants' databases (spec 0033, FR-017 to FR-019): only the connections
/// that serve a tenant go through it, whatever the application configures beside it, and what needs a session of its own
/// (<c>LISTEN</c>, the migration lock) stays on the server.
/// </summary>
public sealed class PostgreSqlTenantPoolerTests {
    private const string Catalog = "Host=db;Port=5432;Database=app;Username=app;Password=secret";

    [Fact]
    public void WithAPooler_OnlyTheConnectionsThatServeATenantGoThroughIt() {
        using var services = Compose(static options => options.PoolerConnectionString = "Host=pgbouncer;Port=6432");
        var stores = services.GetRequiredService<ITenantStoreProvider>();

        using var serving = stores.CreateDataSource("app_acme");
        using var direct = stores.CreateDirectDataSource("app_acme");

        var pooled = Settings(serving.ConnectionString);
        (pooled.Host, pooled.Port, pooled.Database).Should().Be(("pgbouncer", 6432, "app_acme"));
        pooled.Username.Should().Be("app", "what the pooler's string leaves out is the catalog's");
        pooled.NoResetOnClose.Should().BeTrue("the reset makes no sense where a session is shared");
        pooled.MaxPoolSize.Should().Be(4);
        pooled.MaxAutoPrepare.Should().Be(0,
            "a pooler that does not keep prepared statements runs the one another connection prepared");
        var own = Settings(direct.ConnectionString);
        (own.Host, own.Port, own.Database, own.NoResetOnClose).Should().Be(("db", 5432, "app_acme", false));
        own.MaxAutoPrepare.Should().Be(SqlPostgreSqlServiceCollectionExtensions.DefaultMaxAutoPrepare);
        var catalog = Settings(services.GetRequiredService<NpgsqlDataSource>().ConnectionString);
        (catalog.Host, catalog.Port, catalog.Database, catalog.NoResetOnClose).Should().Be(("db", 5432, "app", false));
    }

    [Fact]
    public void ThePoolersConnectionString_DecidesEverySettingButTheDatabase() {
        using var services = Compose(static options => options.PoolerConnectionString =
            "Host=pgbouncer;Port=6432;Database=other;Username=pooled;SSL Mode=Disable;Max Auto Prepare=32;No Reset On Close=false");

        using var serving = services.GetRequiredService<ITenantStoreProvider>().CreateDataSource("app_acme");

        var pooled = Settings(serving.ConnectionString);
        pooled.Database.Should().Be("app_acme", "the tenant's store is the framework's to name");
        (pooled.Username, pooled.SslMode, pooled.MaxAutoPrepare, pooled.NoResetOnClose).Should()
            .Be(("pooled", SslMode.Disable, 32, false));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public void WithoutAPooler_EveryConnectionGoesToTheServer(string? pooler) {
        using var services = Compose(options => options.PoolerConnectionString = pooler);
        var stores = services.GetRequiredService<ITenantStoreProvider>();

        using var serving = stores.CreateDataSource("app_acme");
        using var direct = stores.CreateDirectDataSource("app_acme");

        foreach (var connection in new[] { Settings(serving.ConnectionString), Settings(direct.ConnectionString) })
            (connection.Host, connection.Port, connection.NoResetOnClose, connection.MaxAutoPrepare).Should()
                .Be(("db", 5432, false, SqlPostgreSqlServiceCollectionExtensions.DefaultMaxAutoPrepare));
    }

    // The application's own configuration may hold what the server asks for, such as a password provider.
    [Fact]
    public void ConfigureDataSource_RunsForEveryDataSource_AfterThePoolerIsNamed() {
        var configured = new List<string?>();
        using var services = Compose(options => {
            options.PoolerConnectionString = "Host=pgbouncer;Port=6432";
            options.ConfigureDataSource = db => {
                configured.Add(db.ConnectionStringBuilder.Host + "/" + db.ConnectionStringBuilder.Database);
                db.ConnectionStringBuilder.ApplicationName = "shop";
            };
        });
        var stores = services.GetRequiredService<ITenantStoreProvider>();

        using var serving = stores.CreateDataSource("app_acme");
        using var direct = stores.CreateDirectDataSource("app_acme");
        var catalog = services.GetRequiredService<NpgsqlDataSource>();

        configured.Should().Equal("pgbouncer/app_acme", "db/app_acme", "db/app");
        new[] { serving.ConnectionString, direct.ConnectionString }
            .Should().OnlyContain(static text => Settings(text).ApplicationName == "shop");
        // On the catalog the nodes count each other, by a mark behind the name.
        Settings(catalog.ConnectionString).ApplicationName.Should().StartWith("shop elarion::");
    }

    [Fact]
    public void APoolerWithoutAHost_IsRefusedAtRegistration() {
        var act = () => Compose(static options => options.PoolerConnectionString = "Port=6432").Dispose();

        act.Should().Throw<ArgumentException>().WithMessage("*PoolerConnectionString*names no Host*");
    }

    // A start-up role is a setting of the session: PgBouncer refuses it, and one told to ignore it would drop the role.
    [Fact]
    public void APoolerBesideAHostThatRunsAsAModule_StopsTheHost() {
        StartGaps(static elarion => elarion.UseModuleRoles(static roles => roles.RunAs = "Shipping"), pooler: true)
            .Should().Contain(static gap => gap.Contains("PoolerConnectionString") && gap.Contains("module 'Shipping'"));
        StartGaps(static elarion => elarion.UseModuleRoles(), pooler: true)
            .Should().NotContain(static gap => gap.Contains("PoolerConnectionString"), "a host of all modules has no start-up role");
    }

    // elarion.tenant is a setting of the session too: behind the pooler a statement would run without it.
    [Fact]
    public void APoolerBesideEnforcedTenantRows_StopsTheHost() {
        StartGaps(static elarion => elarion.EnforceTenantRows(), pooler: true)
            .Should().Contain(static gap => gap.Contains("PoolerConnectionString") && gap.Contains("EnforceTenantRows"));
        StartGaps(static elarion => elarion.EnforceTenantRows(), pooler: false)
            .Should().NotContain(static gap => gap.Contains("PoolerConnectionString"));
        StartGaps(static elarion => elarion.EnforceTenantRows(), pooler: true, tenant: "acme")
            .Should().NotContain(static gap => gap.Contains("PoolerConnectionString"),
                "an instance for one tenant serves from the catalog's connections, which go to the server");
    }

    private static NpgsqlConnectionStringBuilder Settings(string connectionString) {
        return new NpgsqlConnectionStringBuilder(connectionString);
    }

    private static ServiceProvider Compose(Action<PostgreSqlTenantStoreOptions> configure) {
        return new ServiceCollection().AddLogging()
            .AddElarionTenantStores(PostgreSqlTenantStores.On(Catalog, configure))
            .BuildServiceProvider();
    }

    private static List<string> StartGaps(Action<IElarionBuilder> configure, bool pooler, string? tenant = null) {
        var host = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        var elarion = new ElarionBuilder(host.Services, host.Configuration, host.Environment);
        elarion.UseTenantStores(
            PostgreSqlTenantStores.On(Catalog,
                postgres => postgres.PoolerConnectionString = pooler ? "Host=pgbouncer;Port=6432" : null),
            stores => stores.Tenant = tenant);
        configure(elarion);
        using var services = host.Services.BuildServiceProvider();
        return [.. elarion.StartChecks.Select(check => check(services)).OfType<string>()];
    }
}

/// <summary>
/// The same on a real server: a relay stands where the pooler would and says which databases were reached through it.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PostgreSqlTenantPoolerIntegrationTests(PostgreSqlMigrationsFixture fixture)
    : IClassFixture<PostgreSqlMigrationsFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ATenantIsServedThroughThePooler_AndProvisionedMigratedActivatedAndErasedPastIt() {
        Assert.SkipUnless(fixture.IsAvailable, fixture.SkipReason);
        var catalog = await fixture.CreateDatabaseAsync(Ct);
        var server = new NpgsqlConnectionStringBuilder(catalog);
        await using var pooler = new Relay(server.Host!, server.Port);
        await using var host = TenantHost.Create(services => services.AddElarionTenantStores(PostgreSqlTenantStores.On(catalog,
            postgres => postgres.PoolerConnectionString = $"Host=127.0.0.1;Port={pooler.Port}")));

        await host.MigrateAsync(Ct);
        await host.Stores.ProvisionAsync("acme", cancellationToken: Ct);
        await host.Stores.MigrateAsync("acme", Ct);
        await host.Stores.SuspendAsync("acme", Ct);
        await host.Stores.ActivateAsync("acme", Ct);

        pooler.Databases.Should().BeEmpty("the migration lock belongs to a session");

        await host.AddContactAsync("acme", "wile", Ct);
        (await host.ContactsAsync("acme", Ct)).Should().Equal("owner", "wile");

        pooler.Databases.Distinct().Should().Equal(server.Database + "_acme");
        var served = pooler.Databases.Count;

        await host.Stores.EraseAsync("acme", Ct);

        pooler.Databases.Should().HaveCount(served, "the store is dropped on the server");
    }

    /// <summary>Passes connections on to the server and notes the database each start-up packet names.</summary>
    private sealed class Relay : IAsyncDisposable {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _accepting;

        public Relay(string host, int port) {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _accepting = AcceptAsync(host, port);
        }

        public int Port { get; }

        public ConcurrentQueue<string> Databases { get; } = new();

        public async ValueTask DisposeAsync() {
            await _stop.CancelAsync();
            _listener.Dispose();
            await _accepting;
            _stop.Dispose();
        }

        private async Task AcceptAsync(string host, int port) {
            var open = new List<Task>();
            try {
                while (true) open.Add(PassOnAsync(await _listener.AcceptTcpClientAsync(_stop.Token), host, port));
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) {
                // Disposed: the open connections end with the token.
            }

            await Task.WhenAll(open);
        }

        private async Task PassOnAsync(TcpClient accepted, string host, int port) {
            using var client = accepted;
            using var server = new TcpClient();
            try {
                await server.ConnectAsync(host, port, _stop.Token);
                var (near, far) = (client.GetStream(), server.GetStream());
                await PassStartUpAsync(near, far);
                await Task.WhenAny(near.CopyToAsync(far, _stop.Token), far.CopyToAsync(near, _stop.Token));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException) {
                // One side closed, or the relay is disposed.
            }
        }

        // Int32 length, Int32 version, then names and values, each ended by a zero byte. A request for GSS or TLS encryption
        // comes before it and has a length of eight: the server's one-byte answer goes back, and the start-up packet follows.
        private async Task PassStartUpAsync(NetworkStream near, NetworkStream far) {
            while (true) {
                var head = new byte[4];
                await near.ReadExactlyAsync(head, _stop.Token);
                var body = new byte[BinaryPrimitives.ReadInt32BigEndian(head) - head.Length];
                await near.ReadExactlyAsync(body, _stop.Token);
                await far.WriteAsync(head, _stop.Token);
                await far.WriteAsync(body, _stop.Token);
                if (body.Length > 4) {
                    var words = Encoding.UTF8.GetString(body, 4, body.Length - 4).Split('\0');
                    Databases.Enqueue(words[Array.IndexOf(words, "database") + 1]);
                    return;
                }

                var answer = new byte[1];
                await far.ReadExactlyAsync(answer, _stop.Token);
                await near.WriteAsync(answer, _stop.Token);
            }
        }
    }
}
