using Elarion.Settings.Sql;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Tests.Settings;

/// <summary>
/// The settings store on PostgreSQL, in an EF Core host and an EF-free host (ADR-0145): the store's table comes from
/// its migration stream. Skips when Docker is unavailable.
/// </summary>
public sealed class PostgreSqlSettingsStoreFixture : PostgreSqlStoreFixture, ISettingsStoreFixture {
    /// <inheritdoc />
    public async Task<StoreHostView> HostAsync(StoreHost kind) {
        return StoreHostView.Of(await GetHostAsync(kind));
    }

    protected override void AddStore(IServiceCollection services) {
        services.AddElarionSqlSettings();
    }
}
