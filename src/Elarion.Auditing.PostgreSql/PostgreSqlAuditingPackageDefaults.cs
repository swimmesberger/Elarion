using System.Reflection;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Hosting;
using Microsoft.Extensions.DependencyInjection;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey, "global::Elarion.Auditing.PostgreSql.PostgreSqlAuditingPackageDefaults")]

namespace Elarion.Auditing.PostgreSql;

/// <summary>
/// The default registration of <c>Elarion.Auditing.PostgreSql</c> (ADR-0152): the audit trail on the host's SQL
/// session, registered when a composed module has an <c>[Auditable]</c> handler and the host names a PostgreSQL
/// database.
/// </summary>
/// <remarks>Called by the generated composition of every host that references this package; an application does not
/// call it.</remarks>
public sealed class PostgreSqlAuditingPackageDefaults : IElarionPackageDefaults {
    /// <inheritdoc />
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        if (!elarion.Uses(ElarionCapability.Auditing) || elarion.Database is not { Kind: ElarionDatabaseKind.PostgreSql }) return;

        // A host that registered an audit trail of its own keeps it. One that registered this trail before, for its
        // retention, keeps its options and gets what depends on the database it names here: under a store per tenant, the
        // tables for the calls in no tenant.
        if (elarion.Services.All(static descriptor =>
                descriptor.ServiceType != typeof(IAuditTrail) || descriptor.ImplementationType == typeof(PostgreSqlAuditTrail)))
            elarion.Services.AddElarionPostgreSqlAuditing();
    }
}
