using System.Collections.Concurrent;
using AwesomeAssertions;
using Elarion.Abstractions.Pipeline;
using Elarion.Settings;
using Elarion.Settings.PostgreSql;
using Elarion.Settings.Sql;
using Elarion.Sql.Sqlite;
using Elarion.Tests.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Elarion.Tests.SqlTenancy;

/// <summary>
/// A settings write in a tenant store under the PostgreSQL change source (ADR-0166, spec 0037): no node listens on the
/// tenant's database, so the write is announced through the change source, on the catalog, once the write's session
/// committed. The stores are SQLite files and the change source's publisher is recorded: the path the notifier takes
/// for a tenant store never runs a statement on the tenant's database.
/// </summary>
public sealed class TenantSettingsNotificationTests(SqliteMigrationsFixture fixture)
    : IClassFixture<SqliteMigrationsFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _catalog = fixture.CreateConnectionString();
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "elarion_tenant_settings_" + Guid.CreateVersion7().ToString("N"));

    private readonly RecordingPublisher _published = new();

    private async Task<TenantHost> HostAsync() {
        var host = TenantHost.Create(services => {
            services.AddLogging();
            services.AddElarionSqliteTenantStores(_catalog, _directory);
            services.AddElarionSqlSettings();
            services.AddElarionPostgreSqlSettingsChanges("Host=unused;Database=unused");
            services.RemoveAll<ISettingsChangePublisher>();
            services.AddSingleton<ISettingsChangePublisher>(_published);
        });
        await host.MigrateAsync(Ct);
        await host.Stores.ProvisionAsync("acme", cancellationToken: Ct);
        return host;
    }

    [Fact]
    public async Task AWriteOutsideATransactionIsAnnouncedAtOnce() {
        await using var host = await HostAsync();

        await using (var scope = host.Enter("acme")) {
            await scope.ServiceProvider.GetRequiredService<ISettingsStore>()
                .SetAsync(SettingsScope.Global, "app.theme", "dark", null, cancellationToken: Ct);
            _published.Keys.Should().Equal("app.theme");
        }
    }

    [Fact]
    public async Task AWriteInsideTheUnitOfWorkIsAnnouncedOnlyAfterTheCommit() {
        await using var host = await HostAsync();

        await using (var scope = host.Enter("acme")) {
            await using var transaction = await scope.ServiceProvider.GetRequiredService<IUnitOfWork>()
                .BeginAsync(UnitOfWorkOptions.Default, Ct);
            await scope.ServiceProvider.GetRequiredService<ISettingsStore>()
                .SetAsync(SettingsScope.Global, "app.theme", "dark", null, cancellationToken: Ct);
            _published.Keys.Should().BeEmpty();

            await transaction.CommitAsync(Ct);
        }

        _published.Keys.Should().Equal("app.theme");
    }

    [Fact]
    public async Task AWriteInARolledBackUnitOfWorkIsNeverAnnounced() {
        await using var host = await HostAsync();

        await using (var scope = host.Enter("acme")) {
            await using var transaction = await scope.ServiceProvider.GetRequiredService<IUnitOfWork>()
                .BeginAsync(UnitOfWorkOptions.Default, Ct);
            await scope.ServiceProvider.GetRequiredService<ISettingsStore>()
                .SetAsync(SettingsScope.Global, "app.theme", "dark", null, cancellationToken: Ct);
            await transaction.RollbackAsync(Ct);
        }

        _published.Keys.Should().BeEmpty();
    }

    [Fact]
    public async Task TheNotifierOfATenantScopeIsThePostgreSqlOne() {
        await using var host = await HostAsync();

        await using var scope = host.Enter("acme");

        scope.ServiceProvider.GetRequiredService<ISqlSettingsChangeNotifier>()
            .Should().BeOfType<PostgreSqlTransactionalSettingsChangeNotifier>();
    }

    private sealed class RecordingPublisher : ISettingsChangePublisher {
        private readonly ConcurrentQueue<string> _keys = new();

        public IReadOnlyList<string> Keys => [.. _keys];

        public void Publish(SettingsScope scope, string key) {
            _keys.Enqueue(key);
        }
    }
}
