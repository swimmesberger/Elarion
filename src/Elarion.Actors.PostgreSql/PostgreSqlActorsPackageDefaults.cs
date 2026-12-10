using System.Reflection;
using Elarion.Abstractions.Hosting;
using Elarion.Actors;
using Microsoft.Extensions.DependencyInjection;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey, "global::Elarion.Actors.PostgreSql.PostgreSqlActorsPackageDefaults")]

namespace Elarion.Actors.PostgreSql;

/// <summary>
/// The default registration of <c>Elarion.Actors.PostgreSql</c> (ADR-0152): the actor state snapshots on the host's
/// database, registered when the host names a PostgreSQL database.
/// </summary>
/// <remarks>Called by the generated composition of every host that references this package; an application does not
/// call it.</remarks>
public sealed class PostgreSqlActorsPackageDefaults : IElarionPackageDefaults {
    /// <inheritdoc />
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        // A host that registered a snapshot store itself keeps it.
        if (elarion.Database is { Kind: ElarionDatabaseKind.PostgreSql }
            && elarion.Services.All(static descriptor => descriptor.ServiceType != typeof(IActorSnapshotStore)))
            elarion.Services.AddElarionPostgreSqlActorSnapshots();
    }
}
