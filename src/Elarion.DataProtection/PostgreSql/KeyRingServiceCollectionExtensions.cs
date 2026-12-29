using Elarion.Abstractions.Hosting;
using Elarion.DataProtection.PostgreSql;
using Elarion.DataProtection.PostgreSql.Migrations;
using Elarion.Sql.Stores;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.Infrastructure;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the Data Protection key ring in the application's PostgreSQL database (ADR-0261).</summary>
public static class KeyRingServiceCollectionExtensions {
    /// <summary>
    /// Keeps the host's Data Protection key ring in its PostgreSQL database, encrypted under the master key of
    /// <see cref="KeyRingOptions"/>, and adds the migration stream <c>Elarion.DataProtection</c> and the <c>key-ring</c>
    /// commands. A host composed with <c>AddElarion</c> on PostgreSQL gets this from the package reference and calls it only to
    /// take the master key from somewhere other than its configuration.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">
    /// The host's configuration; its section <c>Elarion:KeyRing</c> (<see cref="KeyRingOptions.SectionName"/>) wins over
    /// <paramref name="configure"/>.
    /// </param>
    /// <param name="configure">The options from code.</param>
    /// <returns>The same service collection for chaining.</returns>
    /// <remarks>
    /// The host registers its database (<c>AddElarionPostgreSql</c>) and runs the migration plan (<c>AddElarionMigrations</c>).
    /// A key ring it configures with <c>PersistKeysTo…</c> is taken over at start; remove that call in a later release. A
    /// second call registers nothing twice.
    /// </remarks>
    public static IServiceCollection AddElarionPostgreSqlKeyRing(
        this IServiceCollection services,
        IConfiguration? configuration = null,
        Action<KeyRingOptions>? configure = null) {
        ArgumentNullException.ThrowIfNull(services);

        services.AddOptions<KeyRingOptions>().Configure(static options => options.IsAskedFor = true);
        return services.AddAvailableKeyRing(configuration, configure);
    }

    /// <summary>
    /// What the package reference registers on PostgreSQL: the same, but a key ring the host put elsewhere stays there until a
    /// master key is configured.
    /// </summary>
    internal static IServiceCollection AddAvailableKeyRing(
        this IServiceCollection services,
        IConfiguration? configuration,
        Action<KeyRingOptions>? configure = null) {
        var options = services.AddOptions<KeyRingOptions>();
        if (configure is not null) options.Configure(configure);
        // After every Configure, whichever call it came from.
        if (configuration?.GetSection(KeyRingOptions.SectionName) is { } section) options.PostConfigure(section.ReadInto);

        if (services.Any(static descriptor => descriptor.ServiceType == typeof(SqlKeyRingStore))) return services;

        services.AddSingleton<SqlKeyRingStore>();
        // First, so that the setup below runs after Data Protection's own.
        services.AddDataProtection();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IPostConfigureOptions<KeyManagementOptions>, KeyManagementSetup>());
        // In place of Data Protection's own only; a host that names itself another way keeps its name.
        if (services.LastOrDefault(static descriptor => descriptor.ServiceType == typeof(IApplicationDiscriminator)) is { } name
            && name.ImplementationType?.Assembly == typeof(IDataProtectionBuilder).Assembly)
            services.Replace(ServiceDescriptor.Singleton<IApplicationDiscriminator, KeyRingApplicationName>());

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, KeyRingStart>());
        StoreDatabase.AddStream(services, KeyRingMigrations.Stream);
        services.AddCodeMigration<KeyRingTableMigration>();
        services.AddSingleton<IElarionCommand>(KeyRingCommands.Instance);
        return services;
    }

    private static void ReadInto(this IConfigurationSection section, KeyRingOptions options) {
        options.ReadFrom(section);
    }
}
