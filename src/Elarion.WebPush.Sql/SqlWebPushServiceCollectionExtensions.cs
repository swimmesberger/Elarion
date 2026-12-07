using Elarion.Migrations;
using Elarion.Sql.Stores;
using Elarion.WebPush.Sql.Migrations;
using Elarion.WebPush.Sql.Migrations.Keys;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Elarion.WebPush.Sql;

/// <summary>Registers the durable Web Push stores on the SQL session (ADR-0076, ADR-0145).</summary>
public static class SqlWebPushServiceCollectionExtensions {
    /// <summary>
    /// Registers Web Push (<c>AddElarionWebPush</c>) with durable <see cref="IPushSubscriptionStore"/> and
    /// <see cref="IVapidKeyStore"/> on the SQL session, replacing the in-memory defaults, and the migration streams
    /// <c>Elarion.WebPush</c> and <c>Elarion.WebPush.Keys</c> that create their tables.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The host registers its database for the SQL session (<c>AddElarionPostgreSql</c> or <c>AddElarionSqlite</c>),
    /// with or without EF Core contexts on it, and runs the migration plan (<c>AddElarionMigrations</c>), which
    /// creates <c>elarion_push_subscriptions</c> and <c>elarion_vapid_keys</c>. The subscription store is scoped and
    /// writes on the scope's session, so it joins an active unit of work. The VAPID key pair is the application's, read
    /// and written on the catalog session: on a store per tenant it is in the catalog, one pair for every tenant
    /// (ADR-0160), and on a host with one database that is the same database. It is resolved once when
    /// the host starts, outside any caller's transaction (it has to be stored for good before it is used); a start-up
    /// failure — the tables not created yet — is logged and the pair is resolved on first use instead.
    /// </para>
    /// <para>
    /// The VAPID private key is protected at rest through the registered <c>ISettingValueProtector</c> (for example
    /// <c>AddElarionSettingsDataProtection()</c>); resolving the key store without one fails closed. Keys configured
    /// through <see cref="WebPushOptions.PublicKey"/>/<see cref="WebPushOptions.PrivateKey"/> never touch the store. An
    /// application with its own <see cref="IVapidKeyStore"/> (a vault, a KMS) registers it after this call and needs
    /// no protector.
    /// </para>
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Configures the options; <see cref="WebPushOptions.Subject"/> is required.</param>
    /// <returns>The same service collection for chaining.</returns>
    public static IServiceCollection AddElarionSqlWebPush(
        this IServiceCollection services,
        Action<WebPushOptions>? configure = null) {
        ArgumentNullException.ThrowIfNull(services);

        services.AddElarionWebPush(configure);
        services.RemoveAll<IPushSubscriptionStore>();
        services.AddScoped<IPushSubscriptionStore, SqlPushSubscriptionStore>();
        services.RemoveAll<IVapidKeyStore>();
        services.AddSingleton<IVapidKeyStore, SqlVapidKeyStore>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, VapidKeyWarmUp>());

        StoreDatabase.AddStream(services, WebPushMigrations.Stream);
        services.AddCodeMigration<WebPushTablesMigration>();
        StoreDatabase.AddStream(services, VapidKeyMigrations.Stream);
        services.AddCodeMigration<VapidKeyTableMigration>();

        return services;
    }
}

/// <summary>
/// Resolves the VAPID key pair at host start, so its first-use generation and insert never run inside a request's
/// unit of work — where, on SQLite, the insert on the key store's own session would wait for the request's write lock.
/// </summary>
internal sealed class VapidKeyWarmUp(IVapidKeyProvider keys, ILogger<VapidKeyWarmUp> logger) : IHostedService {
    public async Task StartAsync(CancellationToken cancellationToken) {
        try {
            await keys.GetAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested) {
            // Not fatal: the provider retries on first use. Typically the schema is created after the host starts.
            logger.LogWarning(ex, "Could not resolve the Web Push VAPID key pair at start; it is resolved on first use.");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) {
        return Task.CompletedTask;
    }
}
