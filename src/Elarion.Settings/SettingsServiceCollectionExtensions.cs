using Elarion.Abstractions.Coordination;
using Elarion.Abstractions.Serialization;
using Elarion.Abstractions.Settings;
using Elarion.Settings;
using Elarion.Settings.InProcess;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers the Elarion settings subsystem.</summary>
public static class SettingsServiceCollectionExtensions {
    /// <summary>
    /// Registers the settings foundation: the definition catalog, the effective-value resolver, the in-process
    /// store, the source of changes on every node, the scoped <see cref="ISettingsManager"/>, the
    /// re-protector, the legacy-value normalizer, and a startup check that fails the host when a secret definition has no
    /// <see cref="ISettingValueProtector"/>. Swap the sink by registering a different <see cref="ISettingsStore"/>
    /// (for example the EF Core provider) before or after this call — the store registration here uses
    /// <c>TryAdd</c> so an earlier registration wins. Safe to call repeatedly; the options accumulate.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">
    /// Configures <see cref="SettingsOptions"/>, typically
    /// <c>o =&gt; o.AddDefinitions(ElarionSettingDefinitions.All)</c>.
    /// </param>
    public static IServiceCollection AddElarionSettings(
        this IServiceCollection services, Action<SettingsOptions>? configure = null) {
        ArgumentNullException.ThrowIfNull(services);

        var options = services.FirstOrDefault(static d => d.ServiceType == typeof(SettingsOptions))
            ?.ImplementationInstance as SettingsOptions;
        if (options is null) {
            options = new SettingsOptions();
            services.AddSingleton(options);
            services.ConfigureElarionJson(static json => json.TypeInfoResolvers.Add(SettingsJsonContext.Default));
        }

        configure?.Invoke(options);

        services.AddElarionJson();
        services.TryAddSingleton(TimeProvider.System);

        services.AddElarionNodeHints();
        services.TryAddSingleton<ISettingsChangeSource>(static sp => new SettingsChangeSource(
            sp.GetRequiredService<INodeHints>(),
            sp.GetService<ILogger<SettingsChangeSource>>() ?? NullLogger<SettingsChangeSource>.Instance));
        services.TryAddSingleton<ISettingsStore, InProcessSettingsStore>();
        services.TryAddSingleton<ISettingDefinitionCatalog, SettingDefinitionCatalog>();

        // The pin check needs only the catalog and IConfiguration, so it is singleton-safe.
        services.TryAddSingleton<ISettingPins, SettingPins>();

        // What a form asks for, made once per declaration.
        services.TryAddSingleton<SettingFields>();
        services.TryAddScoped<SettingLimits>();

        // Scoped: the store may be scoped (EF Core), and the manager resolves the current request's ICurrentUser.
        services.TryAddScoped<ISettingResolver, SettingResolver>();
        services.TryAddScoped<ISettingsManager, SettingsManager>();
        services.TryAddScoped<ISettingReprotector, SettingReprotector>();
        services.TryAddScoped<ISettingNormalizer, SettingNormalizer>();

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, SettingsStartupValidator>());
        return services;
    }
}
