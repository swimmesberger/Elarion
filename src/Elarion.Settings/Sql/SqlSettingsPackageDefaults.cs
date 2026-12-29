using System.Reflection;
using Elarion.Abstractions.Hosting;
using Elarion.Settings.InProcess;
using Microsoft.Extensions.DependencyInjection;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey, "global::Elarion.Settings.Sql.SqlSettingsPackageDefaults")]

namespace Elarion.Settings.Sql;

/// <summary>
/// The second default registration of <c>Elarion.Settings</c> (ADR-0152): the durable settings store, registered on a host with a SQL
/// database as soon as a module declares a setting or a type injects one of the settings contracts.
/// </summary>
/// <remarks>Called by the generated composition of every host that references this package; an application does not
/// call it.</remarks>
public sealed class SqlSettingsPackageDefaults : IElarionPackageDefaults {
    /// <inheritdoc />
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        // A store the host registered itself stays; the one in memory is what the settings bring without a database.
        if (elarion.Uses(ElarionCapability.Settings)
            && elarion.Database is { IsSql: true }
            && elarion.Services.All(static descriptor => descriptor.ServiceType != typeof(ISettingsStore)
                                                         || descriptor.ImplementationType == typeof(InProcessSettingsStore)))
            elarion.Services.AddElarionSqlSettings();
    }
}
