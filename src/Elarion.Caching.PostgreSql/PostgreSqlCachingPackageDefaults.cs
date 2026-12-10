using System.Reflection;
using Elarion.Abstractions.Hosting;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey, "global::Elarion.Caching.PostgreSql.PostgreSqlCachingPackageDefaults")]

namespace Elarion.Caching.PostgreSql;

/// <summary>
/// The default registration of <c>Elarion.Caching.PostgreSql</c> (ADR-0152): the handler cache's PostgreSQL second
/// level, on the host's database, registered when a composed module caches a handler's results and the host names a
/// PostgreSQL database. Not under a store per tenant (ADR-0160): the second level is one table on one connection
/// string, which there is the tenant catalog's, and a cached result is a tenant's data, which does not belong in the
/// catalog, where erasing the tenant would leave it. The handler cache then keeps its in-process level only; a host
/// that wants a second level registers one itself.
/// </summary>
/// <remarks>Called by the generated composition of every host that references this package; an application does not
/// call it.</remarks>
public sealed class PostgreSqlCachingPackageDefaults : IElarionPackageDefaults {
    /// <inheritdoc />
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        // A host that registered a second level of its own (this one with its own options, or another) keeps it.
        if (elarion.Uses(ElarionCapability.Caching)
            && elarion.Database is {
                Kind: ElarionDatabaseKind.PostgreSql, IsTenantCatalog: false, ConnectionString: { } connectionString
            }
            && elarion.Services.All(static descriptor => descriptor.ServiceType != typeof(IDistributedCache)))
            elarion.Services.AddElarionPostgreSqlHandlerCaching(connectionString);
    }
}
