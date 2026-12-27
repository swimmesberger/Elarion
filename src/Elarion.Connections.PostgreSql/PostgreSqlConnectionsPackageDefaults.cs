using System.Reflection;
using Elarion.Abstractions.Hosting;
using Microsoft.Extensions.DependencyInjection;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey, "global::Elarion.Connections.PostgreSql.PostgreSqlConnectionsPackageDefaults")]

namespace Elarion.Connections.PostgreSql;

/// <summary>
/// The default registration of <c>Elarion.Connections.PostgreSql</c> (ADR-0152, ADR-0282): client calls across the nodes,
/// registered when the host names a PostgreSQL database. A host on SQLite, or with no database, is one node, whose
/// connections <c>IClientCalls</c> reaches without it.
/// </summary>
/// <remarks>Called by the generated composition of every host that references this package; an application does not
/// call it.</remarks>
public sealed class PostgreSqlConnectionsPackageDefaults : IElarionPackageDefaults {
    /// <inheritdoc />
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        // A host that brings its own relay keeps it.
        if (elarion.Database is { Kind: ElarionDatabaseKind.PostgreSql }
            && elarion.Services.All(static descriptor => descriptor.ServiceType != typeof(IClientCallRelay)))
            elarion.Services.AddElarionPostgreSqlClientCalls();
    }
}
