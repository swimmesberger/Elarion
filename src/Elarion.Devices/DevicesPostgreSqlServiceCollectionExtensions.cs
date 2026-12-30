using Elarion.Abstractions.Connections;
using Elarion.ClientCommands;
using Elarion.Connections;
using Elarion.Devices;
using Elarion.Devices.PostgreSql;
using Elarion.Devices.PostgreSql.Migrations;
using Elarion.Devices.PostgreSql.WorkMigrations;
using Elarion.Migrations;
using Elarion.Sql.Stores;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers devices on the application's PostgreSQL database (spec 0111, ADR-0269).</summary>
public static class DevicesPostgreSqlServiceCollectionExtensions {
    /// <summary>
    /// Registers <see cref="IDevices"/>, <see cref="IDeviceCredentials"/> and <see cref="HmacChallengeVerifier"/> on the
    /// host's PostgreSQL database, and the migration streams that create their tables: <c>Elarion.Devices</c>,
    /// <c>Elarion.Devices.Work</c> with the configuration versions and <c>Elarion.ClientCommands</c> with the commands.
    /// </summary>
    /// <remarks>
    /// The host registers its database (<c>UsePostgreSql</c>), with or without EF Core contexts on it, and runs the migration
    /// plan (<c>AddElarionMigrations</c>). <see cref="IDevices"/> writes in the caller's unit of work.
    /// <para>
    /// A host that allows device keys (<see cref="DeviceOptions.AllowDeviceKeys"/>) stores them encrypted (ADR-0262), so it
    /// also registers an <c>IColumnProtector</c>: <c>AddElarionColumnProtection()</c> from <c>Elarion.DataProtection</c>, or
    /// its own. Without one it does not start, and neither does a host that has stored keys and does not allow them.
    /// Register the migration plan before this call, because the start looks at the keys after the plan has run.
    /// </para>
    /// <para>
    /// A command to a device is a message of the queue <c>devices.command</c>, so this adds the queues
    /// (<c>AddElarionQueues()</c>), and at least one node has to run their worker.
    /// </para>
    /// <para>
    /// The open connections and streams of a device that is blocked, retired or paired again end on every node, and a client call
    /// (<c>IClientCalls</c>) reaches a device on whichever node it is: this adds the connection kernel and
    /// <c>AddElarionPostgreSqlClientCalls()</c>.
    /// </para>
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Changes the options; a repeated call changes the same ones.</param>
    /// <returns>The same service collection for chaining.</returns>
    public static IServiceCollection AddElarionPostgreSqlDevices(
        this IServiceCollection services, Action<DeviceOptions>? configure = null) {
        DeviceRegistration.AddCore(services, configure);
        services.TryAddSingleton<DeviceStores>();
        services.TryAddSingleton<IDeviceStores>(static provider => provider.GetRequiredService<DeviceStores>());
        services.AddScoped<IDeviceStore, PostgreSqlDeviceStore>();
        services.AddScoped<IDeviceNotes, PostgreSqlDeviceNotes>();
        services.AddSingleton<IDeviceCredentialStore, PostgreSqlDeviceCredentialStore>();
        services.AddSingleton<IDevicePresenceStore, PostgreSqlDevicePresenceStore>();
        services.TryAddScoped<PostgreSqlDeviceOpenWorkStore>();
        services.AddScoped<IDeviceOpenWorkStore>(static provider => provider.GetRequiredService<PostgreSqlDeviceOpenWorkStore>());
        services.AddSingleton<IDeviceLinkStore, PostgreSqlDeviceLinkStore>();
        services.TryAddScoped<DeviceOpenWorkNotice>();
        services.TryAddSingleton<DeviceKeyCiphers>();
        services.TryAddScoped<DeviceChangeNotice>();

        StoreDatabase.AddStream(services, DeviceMigrations.Stream);
        services.AddCodeMigration<DeviceIdentityTablesMigration>();
        services.AddCodeMigration<DeviceKeyProtectionMigration>();
        services.AddCodeMigration<DevicesTableMigration>();
        services.AddCodeMigration<DeviceStatusTablesMigration>();
        services.AddCodeMigration<DeviceLinkNumberMigration>();
        services.AddCodeMigration<DevicesWithoutTenantMigration>();
        StoreDatabase.AddStream(services, DeviceWorkMigrations.Stream);
        services.AddCodeMigration<DeviceConfigurationTableMigration>();
        // The commands, whatever the host has for client commands (FR-028).
        CommandLedgerRegistration.AddPostgreSqlLedger<DeviceCommandLayer>(services, DeviceCommandLayer.QueueName);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, DeviceKeyProtectionStart>());
        services.AddElarionSignInCheck<DeviceSignInCheck>();
        // A relay the host brought itself stays.
        if (services.All(static descriptor => descriptor.ServiceType != typeof(IClientCallRelay)))
            services.AddElarionPostgreSqlClientCalls();
        return services;
    }
}
