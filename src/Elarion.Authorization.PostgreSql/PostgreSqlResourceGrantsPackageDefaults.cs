using System.Reflection;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Hosting;
using Microsoft.Extensions.DependencyInjection;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey,
    "global::Elarion.Authorization.PostgreSql.PostgreSqlResourceGrantsPackageDefaults")]

namespace Elarion.Authorization.PostgreSql;

/// <summary>
/// The default registration of <c>Elarion.Authorization.PostgreSql</c> (ADR-0152): the resource grants and their point check, registered
/// on a host with PostgreSQL as soon as something uses <see cref="IResourceGrantStore"/> or a resource filter reads shares.
/// </summary>
/// <remarks>Called by the generated composition of every host that references this package; an application does not
/// call it.</remarks>
public sealed class PostgreSqlResourceGrantsPackageDefaults : IElarionPackageDefaults {
    /// <inheritdoc />
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        // A store the host registered itself stays.
        if (elarion.Uses(ElarionCapability.ResourceGrants)
            && elarion.Database is { Kind: ElarionDatabaseKind.PostgreSql }
            && elarion.Services.All(static descriptor => descriptor.ServiceType != typeof(IResourceGrantStore)))
            elarion.Services.AddElarionPostgreSqlResourceGrants();
    }
}
