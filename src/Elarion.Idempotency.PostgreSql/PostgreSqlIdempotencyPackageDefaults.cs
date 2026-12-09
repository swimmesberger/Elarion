using System.Reflection;
using Elarion.Abstractions.Hosting;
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
        // A host that registered this store itself, with its purge options, keeps them; an in-memory store registered
        // beside the database (the in-memory event bus's) is replaced, as AddElarionPostgreSqlIdempotency does.
        if (elarion.Database is { Kind: ElarionDatabaseKind.PostgreSql }
            && elarion.Services.All(static descriptor =>
                descriptor.ImplementationType != typeof(PostgreSqlIdempotencyStore)))
            elarion.Services.AddElarionPostgreSqlIdempotency();
    }
}
