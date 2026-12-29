using System.Reflection;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Hosting;
using Elarion.Hosting;
using Elarion.Hosting.Defaults;
using Microsoft.Extensions.DependencyInjection;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey,
    "global::Elarion.Authorization.PostgreSql.PostgreSqlResourceGrantsPackageDefaults")]

namespace Elarion.Authorization.PostgreSql;

/// <summary>
/// The default registration of <c>Elarion.Sql.PostgreSql</c> (ADR-0152): the resource grants and their point check, registered
/// on a host with PostgreSQL as soon as something uses <see cref="IResourceGrantStore"/> or a resource filter reads shares.
/// </summary>
/// <remarks>Called by the generated composition of every host that references this package; an application does not
/// call it.</remarks>
public sealed class PostgreSqlResourceGrantsPackageDefaults : IElarionPackageDefaults {
    /// <inheritdoc />
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        // A store the host registered itself stays.
        if (!elarion.Uses(ElarionCapability.ResourceGrants)
            || elarion.Database is not { Kind: ElarionDatabaseKind.PostgreSql }
            || elarion.Services.Any(static descriptor => !descriptor.IsKeyedService && descriptor.ServiceType == typeof(IResourceGrantStore)))
            return;

        // So does the host's own authorizer, which decides about more than grants. The one that denies everything is what
        // AddElarionAuthorization stands in with, and gives way.
        var hasOwnAuthorizer = elarion.Services.Any(static descriptor =>
            !descriptor.IsKeyedService && descriptor.ServiceType == typeof(IResourceAuthorizer)
                                       && descriptor.ImplementationType?.Assembly != typeof(ElarionComposition).Assembly);
        HostRegistrations.Keep(elarion.Services, static services => services.AddElarionPostgreSqlResourceGrants(),
            hasOwnAuthorizer ? [typeof(IResourceAuthorizer)] : []);
    }
}
