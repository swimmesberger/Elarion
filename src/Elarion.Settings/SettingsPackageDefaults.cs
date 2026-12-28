using System.Reflection;
using Elarion.Abstractions.Hosting;
using Elarion.Settings.InProcess;
using Elarion.Settings.Operations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey, "global::Elarion.Settings.SettingsPackageDefaults")]

namespace Elarion.Settings;

/// <summary>
/// What <c>Elarion.Settings</c> adds to a host composed with <c>AddElarion</c> (ADR-0152): the start check that refuses a host
/// which names the module <c>Settings</c> and registered no settings, or keeps them in memory beside a database (spec 0163,
/// FR-005). It registers neither the settings nor a store: both are the host's choice.
/// </summary>
/// <remarks>Called by the generated composition of every host that references this package; an application does not
/// call it.</remarks>
public sealed class SettingsPackageDefaults : IElarionPackageDefaults {
    internal const string MissingSettings =
        "Module Settings operates the application's settings, and the settings subsystem is not registered: call "
        + "AddElarionSettings(), and AddElarionSqlSettings() (Elarion.Settings.Sql) to keep them in the database, or take "
        + "\"Settings\" out of [assembly: OptInModules].";

    internal const string MissingStore =
        "Module Settings operates the application's settings, and the host keeps them in memory, where a restart forgets what a "
        + "person set: call AddElarionSqlSettings() (Elarion.Settings.Sql) to keep them in the database, or take \"Settings\" out "
        + "of [assembly: OptInModules].";

    // They stand in until the settings are registered, which may be after AddElarion, so that the host is refused with the
    // sentence above and not by the container, which would name a constructor parameter.
    private static readonly Func<IServiceProvider, ISettingsManager> MissingManager =
        static _ => throw new InvalidOperationException(MissingSettings);

    private static readonly Func<IServiceProvider, ISettingDefinitionCatalog> MissingCatalog =
        static _ => throw new InvalidOperationException(MissingSettings);

    /// <inheritdoc />
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        var services = elarion.Services;
        // The module's own registration put its handlers there, unless the host does not name it or switched it off.
        if (services.All(static descriptor => descriptor.IsKeyedService || descriptor.ServiceType != typeof(ListSettingsHandler)))
            return;

        services.AddElarionAuditing();
        var database = elarion.Database?.Kind;
        elarion.CheckAtStart(_ => Find<SettingsSubsystem>(services) is null ? MissingSettings
            : database is ElarionDatabaseKind.PostgreSql or ElarionDatabaseKind.Sqlite
              && Find<ISettingsStore>(services)?.ImplementationType == typeof(InProcessSettingsStore) ? MissingStore
            : null);
        if (Find<ISettingsManager>(services) is not null) return;

        services.TryAddScoped(MissingManager);
        services.TryAddSingleton(MissingCatalog);
    }

    /// <summary>Takes the stand-ins out again, when the host registers the settings after <c>AddElarion</c>.</summary>
    internal static void RemoveStandIns(IServiceCollection services) {
        for (var i = services.Count - 1; i >= 0; i--)
            if (!services[i].IsKeyedService
                && (ReferenceEquals(services[i].ImplementationFactory, MissingManager)
                    || ReferenceEquals(services[i].ImplementationFactory, MissingCatalog)))
                services.RemoveAt(i);
    }

    private static ServiceDescriptor? Find<TService>(IServiceCollection services) {
        return services.LastOrDefault(static descriptor => !descriptor.IsKeyedService && descriptor.ServiceType == typeof(TService));
    }
}
