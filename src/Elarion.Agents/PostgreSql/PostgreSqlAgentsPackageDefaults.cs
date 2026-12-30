using System.Reflection;
using Elarion.Abstractions.Agents;
using Elarion.Abstractions.Hosting;
using Microsoft.Extensions.DependencyInjection;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey, "global::Elarion.Agents.PostgreSql.PostgreSqlAgentsPackageDefaults")]

namespace Elarion.Agents.PostgreSql;

/// <summary>
/// The second default registration of <c>Elarion.Agents</c> (ADR-0152, ADR-0207): the durable agent session store,
/// registered when the host names a PostgreSQL database, in place of the file-system store.
/// </summary>
/// <remarks>Called by the generated composition of every host that references this package; an application does not
/// call it.</remarks>
public sealed class PostgreSqlAgentsPackageDefaults : IElarionPackageDefaults {
    /// <inheritdoc />
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        // A store the host registered itself stays; the files are what the agents bring without a database.
        if ((elarion.Uses(ElarionCapability.Agents) || elarion.Options<AgentsOptions>().Independent is not null)
            && elarion.Database is { Kind: ElarionDatabaseKind.PostgreSql }
            && elarion.Services.All(static descriptor => descriptor.IsKeyedService
                                                         || descriptor.ServiceType != typeof(IAgentSessionStore)
                                                         || SessionDirectory.IsStandIn(descriptor)
                                                         || descriptor.ImplementationType == typeof(PostgreSqlAgentSessionStore)))
            elarion.Services.AddElarionPostgreSqlAgentSessions();
    }
}
