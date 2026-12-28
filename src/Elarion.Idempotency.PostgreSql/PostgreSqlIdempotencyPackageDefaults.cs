using System.Reflection;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.Idempotency;
using Microsoft.Extensions.DependencyInjection;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey, "global::Elarion.Idempotency.PostgreSql.PostgreSqlIdempotencyPackageDefaults")]

namespace Elarion.Idempotency.PostgreSql;

/// <summary>
/// The default registration of <c>Elarion.Idempotency.PostgreSql</c> (ADR-0152): the durable idempotency store and
/// inbox, registered when the host names a PostgreSQL database.
/// </summary>
/// <remarks>Called by the generated composition of every host that references this package; an application does not
/// call it.</remarks>
public sealed class PostgreSqlIdempotencyPackageDefaults : IElarionPackageDefaults {
    /// <inheritdoc />
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        // A consumer of integration events on a bus that is not transactional needs the inbox, and the bus may be registered
        // later than this runs, so every consumer counts.
        if (!elarion.Uses(ElarionCapability.Idempotency) && !elarion.Uses(ElarionCapability.EventConsumers))
            return;

        // A store the host registered itself stays; the framework's stand-in in memory, which the in-memory event bus
        // registers, is replaced.
        if (elarion.Database is { Kind: ElarionDatabaseKind.PostgreSql }
            && elarion.Services.All(static descriptor => descriptor.ServiceType != typeof(IIdempotencyStore)
                                                         || descriptor.ImplementationType?.Assembly
                                                         == typeof(IdempotencyServiceCollectionExtensions).Assembly))
            elarion.Services.AddElarionPostgreSqlIdempotency();
    }
}
