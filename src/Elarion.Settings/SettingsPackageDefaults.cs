using System.Reflection;
using Elarion.Abstractions.Hosting;
using Microsoft.Extensions.DependencyInjection;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey, "global::Elarion.Settings.SettingsPackageDefaults")]

namespace Elarion.Settings;

/// <summary>
/// The default registration of <c>Elarion.Settings</c> (ADR-0152): the settings, registered when the host names a database and a module
/// declares a setting or a type injects one of their contracts. <c>Elarion.Settings.Sql</c> keeps them in a SQL database.
/// </summary>
/// <remarks>Called by the generated composition of every host that references this package; an application does not
/// call it.</remarks>
public sealed class SettingsPackageDefaults : IElarionPackageDefaults {
    /// <inheritdoc />
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        // Without a database the store would be memory by accident; UseInMemory() says it is meant.
        if (elarion.Uses(ElarionCapability.Settings) && elarion.Database is not null)
            elarion.Services.AddElarionSettings();
    }
}
