using System.Reflection;
using Elarion.Abstractions.Connections;
using Elarion.Abstractions.Hosting;
using Elarion.ClientCommands;
using Elarion.Hosting.Defaults;
using Microsoft.Extensions.DependencyInjection;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey, "global::Elarion.ClientCommands.ClientCommandsPackageDefaults")]

namespace Elarion.ClientCommands;

/// <summary>
/// The default registration of <c>Elarion.ClientCommands</c> (spec 0144, FR-020): a host on PostgreSQL gets the store. A host on
/// another database registers nothing, and a composed client command then refuses the start.
/// </summary>
/// <remarks>Called by the generated composition of every host that references this package; an application does not
/// call it.</remarks>
public sealed class ClientCommandsPackageDefaults : IElarionPackageDefaults {
    /// <inheritdoc />
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        if (elarion.Uses(ElarionCapability.ClientCommands)
            && elarion.Database is { Kind: ElarionDatabaseKind.PostgreSql }
            && elarion.Services.All(static descriptor => descriptor.IsKeyedService || descriptor.ServiceType != typeof(IClientCommands)))
            HostRegistrations.Keep(elarion.Services, static services => services.AddElarionPostgreSqlClientCommands(),
                typeof(IClientCommandInbox));
    }
}
