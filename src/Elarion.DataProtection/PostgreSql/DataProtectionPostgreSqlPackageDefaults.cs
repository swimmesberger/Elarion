using System.Reflection;
using Elarion.Abstractions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey, "global::Elarion.DataProtection.PostgreSql.DataProtectionPostgreSqlPackageDefaults")]

namespace Elarion.DataProtection.PostgreSql;

/// <summary>
/// The second default registration of <c>Elarion.DataProtection</c> (ADR-0152, ADR-0261): the key ring in the host's
/// PostgreSQL database, with the master key of the section <c>Elarion:KeyRing</c>, and the checks of the master key at start.
/// A host that configured another place for its key ring keeps it until it sets a master key; a host on SQLite or without a
/// database keeps its key ring where it was.
/// </summary>
/// <remarks>Called by the generated composition of every host that references this package; an application does not
/// call it.</remarks>
public sealed class DataProtectionPostgreSqlPackageDefaults : IElarionPackageDefaults {
    /// <inheritdoc />
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        switch (elarion.Database?.Kind) {
            case ElarionDatabaseKind.PostgreSql:
                elarion.Services.AddAvailableKeyRing(elarion.Configuration);
                elarion.CheckAtStart(static provider => KeyRingConfiguration.Gap(provider));
                break;
            case ElarionDatabaseKind.Sqlite when !elarion.Environment.IsDevelopment()
                                                 && !string.IsNullOrWhiteSpace(elarion.Configuration[MasterKeys.MasterKeySetting]):
                elarion.CheckAtStart(static _ => KeyRingConfiguration.RefusesSqlite);
                break;
        }
    }
}
