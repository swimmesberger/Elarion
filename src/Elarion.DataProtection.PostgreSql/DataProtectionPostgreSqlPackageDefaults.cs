using System.Reflection;
using Elarion.Abstractions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey, "global::Elarion.DataProtection.PostgreSql.DataProtectionPostgreSqlPackageDefaults")]

namespace Elarion.DataProtection.PostgreSql;

/// <summary>
/// The default registration of <c>Elarion.DataProtection.PostgreSql</c> (ADR-0152, ADR-0261): the key ring in the host's
/// PostgreSQL database, with the master key of the section <c>Elarion:KeyRing</c>, and the checks of the master key at start.
/// A host without a database keeps its key ring where it was; one on SQLite is refused outside Development.
/// </summary>
/// <remarks>Called by the generated composition of every host that references this package; an application does not
/// call it.</remarks>
public sealed class DataProtectionPostgreSqlPackageDefaults : IElarionPackageDefaults {
    /// <inheritdoc />
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        switch (elarion.Database?.Kind) {
            case ElarionDatabaseKind.PostgreSql:
                elarion.Services.AddElarionPostgreSqlKeyRing(elarion.Configuration);
                elarion.CheckAtStart(static provider => KeyRingConfiguration.Gap(provider));
                break;
            case ElarionDatabaseKind.Sqlite when !elarion.Environment.IsDevelopment():
                elarion.CheckAtStart(static _ => KeyRingConfiguration.RefusesSqlite);
                break;
        }
    }
}
