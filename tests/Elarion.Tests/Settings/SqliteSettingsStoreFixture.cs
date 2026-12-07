using Elarion.Settings.Sql;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Tests.Settings;

/// <summary>
/// The settings store on SQLite, in an EF Core host and an EF-free host (ADR-0145): the store's table comes from its
/// migration stream. SQLite runs in process, so these suites always run.
/// </summary>
public sealed class SqliteSettingsStoreFixture : SqliteStoreFixture, ISettingsStoreFixture {
    /// <inheritdoc />
    public async Task<StoreHostView> HostAsync(StoreHost kind) {
        return StoreHostView.Of(await GetHostAsync(kind));
    }

    protected override void AddStore(IServiceCollection services) {
        services.AddElarionSqlSettings();
    }
}
