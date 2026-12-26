using Elarion;
using Elarion.Abstractions.Queues;
using Elarion.Migrations;
using Elarion.Sql;
using Elarion.Sql.Stores;
using Elarion.WebPush;
using Elarion.WebPush.Sql;
using Elarion.WebPush.Sql.Migrations;
using Elarion.WebPush.Sql.Migrations.Keys;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the durable Web Push stores on the SQL session (ADR-0076, ADR-0145).</summary>
public static class SqlWebPushServiceCollectionExtensions {
    /// <summary>
    /// Registers Web Push (<c>AddElarionWebPush</c>) with durable <see cref="IPushSubscriptionStore"/> and
    /// <see cref="IVapidKeyStore"/> on the SQL session, replacing the in-memory defaults, <see cref="IWebPushQueue"/> on the
    /// host's queues (spec 0123), and the migration streams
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
        services.TryAddScoped<SqlPushSubscriptionStore>();
        services.AddScoped<IPushSubscriptionStore>(static sp => sp.GetRequiredService<SqlPushSubscriptionStore>());
        services.RemoveAll<IWebPushQueue>();
        services.AddScoped<IWebPushQueue>(static sp => new SqlWebPushQueue(sp.GetRequiredService<ISqlSession>(),
            sp.GetService<IQueueStore>() ?? throw new InvalidOperationException(
                "IWebPushQueue needs the queues, which this host has not registered. A host composed with AddElarion has them "
                + "once it names its SQL database (UsePostgreSql or UseSqlite); any other host calls services.AddElarionQueues()."),
            sp.GetRequiredService<WebPushOptions>(), sp.GetRequiredService<TimeProvider>()));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IQueueHandlerSource, WebPushDeliveries>());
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
