using System.Collections.Concurrent;
using AwesomeAssertions;
using Elarion.Abstractions.Pipeline;
using Elarion.Settings;
using Elarion.Settings.PostgreSql;
using Elarion.Settings.Sql;
using Elarion.Sql.Sqlite;
using Elarion.Testing.Sql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Elarion.Tests.SqlTenancy;

/// <summary>
/// A settings write in a tenant store under the PostgreSQL change source (ADR-0166, spec 0037): no node listens on the
/// tenant's database, so the write is announced through the change source, on the catalog, once the write's session
/// committed. The stores are SQLite files of the tenant store fixture, and the change source's publisher is recorded: the
/// path the notifier takes for a tenant store never runs a statement on the tenant's database.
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

    [Fact]
    public async Task TheNotifierOfATenantScopeIsThePostgreSqlOne() {
        await using var scope = await host.BeginScopeAsync("acme", cancellationToken: Ct);

        scope.GetRequiredService<ISqlSettingsChangeNotifier>()
            .Should().BeOfType<PostgreSqlTransactionalSettingsChangeNotifier>();
    }

    /// <summary>The tenancy tests' plan with the SQL settings store and the PostgreSQL change source, tenant acme.</summary>
    public sealed class SettingsHost() : TenantStoreTestFixture(SqliteTestServer.Default, "acme"), IAsyncLifetime {
        private ServiceProvider? _provider;

        public RecordingPublisher Published { get; } = new();

        protected override ValueTask<IServiceProvider> StartHostAsync(ElarionTestDatabase database,
            CancellationToken cancellationToken) {
            var services = TenantHost.Register(s => {
                s.AddLogging();
                s.AddElarionSqliteTenantStores(database.ConnectionString, database.TenantDirectory!);
                s.AddElarionSqlSettings();
                s.AddElarionPostgreSqlSettingsChanges("Host=unused;Database=unused");
                s.RemoveAll<ISettingsChangePublisher>();
                s.AddSingleton<ISettingsChangePublisher>(Published);
            });
            _provider = services.BuildServiceProvider();
            return ValueTask.FromResult<IServiceProvider>(_provider);
        }

        protected override async ValueTask StopHostAsync() {
            if (_provider is not null) await _provider.DisposeAsync();
        }
    }

    public sealed class RecordingPublisher : ISettingsChangePublisher {
        private readonly ConcurrentQueue<string> _keys = new();

        public IReadOnlyList<string> Keys => [.. _keys];

        public void Clear() {
            _keys.Clear();
        }

        public void Publish(SettingsScope scope, string key) {
            _keys.Enqueue(key);
        }
    }
}
