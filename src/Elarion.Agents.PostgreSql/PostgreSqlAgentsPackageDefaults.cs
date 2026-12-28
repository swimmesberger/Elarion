using System.Reflection;
using Elarion.Abstractions.Hosting;
using Microsoft.Extensions.DependencyInjection;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey, "global::Elarion.Agents.PostgreSql.PostgreSqlAgentsPackageDefaults")]

namespace Elarion.Agents.PostgreSql;

/// <summary>
/// The default registration of <c>Elarion.Agents.PostgreSql</c> (ADR-0152, ADR-0207): the durable agent session store,
/// registered when the host names a PostgreSQL database, in place of the file-system store.
/// </summary>
/// <remarks>Called by the generated composition of every host that references this package; an application does not
/// call it.</remarks>
public sealed class PostgreSqlAgentsPackageDefaults : IElarionPackageDefaults {
    /// <inheritdoc />
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        if (elarion.Uses(ElarionCapability.Agents) && elarion.Database is { Kind: ElarionDatabaseKind.PostgreSql })
            elarion.Services.AddElarionPostgreSqlAgentSessions();
    }
}
