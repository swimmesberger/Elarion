using AwesomeAssertions;
using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.Pipeline;
using Elarion.Settings;
using Elarion.Settings.Sql;
using Elarion.Sql.Sqlite;
using Elarion.Sql.Tenancy;
using Elarion.Testing.Sql;
using Elarion.Tests.Settings;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.SqlTenancy;

/// <summary>
/// A settings write in a tenant store is told to the nodes of the host with the commit of the tenant's database (ADR-0166,
/// ADR-0300), and never when the write is rolled back.
/// </summary>
public sealed class TenantSettingsNotificationTests(TenantSettingsNotificationTests.SettingsHost host)
    : IClassFixture<TenantSettingsNotificationTests.SettingsHost> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AWriteOutsideATransactionIsAnnouncedAtOnce() {
        host.Published.Clear();

        await host.RunInScopeAsync("acme", async (services, ct) => {
            await services.GetRequiredService<ISettingsStore>()
                .SetAsync(SettingsScope.Global, "app.theme", "dark", null, cancellationToken: ct);
            host.Published.Keys.Should().Equal("app.theme");
        }, cancellationToken: Ct);
    }

    [Fact]
    public async Task AWriteInsideTheUnitOfWorkIsAnnouncedOnlyAfterTheCommit() {
        host.Published.Clear();

        await host.RunInScopeAsync("acme", async (services, ct) => {
            await using var transaction = await services.GetRequiredService<IUnitOfWork>()
                .BeginAsync(UnitOfWorkOptions.Default, ct);
            await services.GetRequiredService<ISettingsStore>()
                .SetAsync(SettingsScope.Global, "app.theme", "dark", null, cancellationToken: ct);
            host.Published.Keys.Should().BeEmpty();

            await transaction.CommitAsync(ct);
        }, cancellationToken: Ct);

        host.Published.Keys.Should().Equal("app.theme");
    }

    [Fact]
    public async Task AWriteInARolledBackTestScopeIsNeverAnnounced() {
        await using (var scope = await host.BeginScopeAsync("acme", cancellationToken: Ct)) {
            host.Published.Clear();
            await scope.GetRequiredService<ISettingsStore>()
                .SetAsync(SettingsScope.Global, "app.theme", "dark", null, cancellationToken: Ct);
        }

        host.Published.Keys.Should().BeEmpty();
    }

    /// <summary>The tenancy tests' plan with the SQL settings store, tenant acme.</summary>
    public sealed class SettingsHost() : TenantStoreTestFixture(SqliteTestServer.Default, "acme"), IAsyncLifetime {
        private ServiceProvider? _provider;

        internal SettingsChangeLog Published { get; } = new();

        protected override ValueTask<IServiceProvider> StartHostAsync(ElarionTestDatabase database,
            CancellationToken cancellationToken) {
            var services = TenantHost.Register(s => {
                s.AddLogging();
                s.AddElarionTenantStores(SqliteTenantStores.In(database.ConnectionString, database.TenantDirectory!));
                s.AddElarionSqlSettings();
            });
            _provider = services.BuildServiceProvider();
            _provider.GetRequiredService<INodeHints>().Listen(SettingsChangeHint.Channel, Published);
            return ValueTask.FromResult<IServiceProvider>(_provider);
        }

        protected override async ValueTask StopHostAsync() {
            if (_provider is not null) await _provider.DisposeAsync();
        }
    }
}
