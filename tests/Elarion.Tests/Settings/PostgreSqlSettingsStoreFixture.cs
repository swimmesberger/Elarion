using Elarion.Settings.Sql;
using Elarion.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Settings;

/// <summary>
/// The settings store on PostgreSQL, in an EF Core host and an EF-free host (ADR-0145): the store's table comes from
/// its migration stream. Skips when Docker is unavailable.
/// </summary>
public sealed class PostgreSqlSettingsStoreFixture : PostgreSqlStoreFixture, ISettingsStoreFixture {
    /// <inheritdoc />
    public async Task<StoreHostView> HostAsync(StoreHost kind) {
        var host = await GetHostAsync(kind);
        // It is one of several nodes, whose watches fire once when it begins to hear the others.
        await host.Services.HearsSettingsAsync(TestContext.Current.CancellationToken);
        return StoreHostView.Of(host);
    }

    protected override void AddStore(IServiceCollection services) {
        services.AddElarionSqlSettings();
    }
}
