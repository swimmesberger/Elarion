using System.Reflection;
using Elarion.Abstractions.Hosting;
using Microsoft.Extensions.DependencyInjection;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey, "global::Elarion.ClientEvents.PostgreSql.PostgreSqlClientEventsPackageDefaults")]

namespace Elarion.ClientEvents.PostgreSql;

/// <summary>
/// The default registration of <c>Elarion.ClientEvents.PostgreSql</c> (ADR-0152): client events across the nodes,
/// through PostgreSQL <c>LISTEN/NOTIFY</c> on the host's own data source, registered when the host names a PostgreSQL
/// database. With a store per tenant that is the tenant catalog: a notification holds no tenant's data, and every node
/// listens on the one database all of them share. A host on SQLite, or with no database, keeps the in-process fan-out,
/// which reaches the browsers connected to its one node.
/// </summary>
/// <remarks>Called by the generated composition of every host that references this package; an application does not
/// call it.</remarks>
public sealed class PostgreSqlClientEventsPackageDefaults : IElarionPackageDefaults {
    /// <inheritdoc />
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        // A host that registered a broadcaster itself (this one with its own options, or another) keeps it; the
        // in-process fan-out the client-event runtime registers is the one this replaces.
        if (elarion.Database is { Kind: ElarionDatabaseKind.PostgreSql }
            && elarion.Services.All(static descriptor => descriptor.ServiceType != typeof(IClientEventBroadcaster)
                                                         || descriptor.ImplementationType?.Assembly
                                                         == typeof(ClientEventsBuilder).Assembly))
            elarion.Services.AddElarionPostgreSqlClientEvents();
    }
}
