using System.Reflection;
using Elarion.Abstractions.Hosting;
using Elarion.Hosting.Defaults;
using Microsoft.Extensions.DependencyInjection;

[assembly: AssemblyMetadata(IElarionPackageDefaults.ManifestKey,
    "global::Elarion.AppPasswords.PostgreSql.PostgreSqlAppPasswordsPackageDefaults")]

namespace Elarion.AppPasswords.PostgreSql;

/// <summary>
/// The default registration of <c>Elarion.AppPasswords</c> (ADR-0152): app passwords and service accounts with their
/// durable store, registered on a host with PostgreSQL as soon as something uses <see cref="IAppPasswords"/> or
/// <see cref="IServiceAccounts"/>.
/// </summary>
/// <remarks>Called by the generated composition of every host that references this package; an application does not
/// call it.</remarks>
public sealed class PostgreSqlAppPasswordsPackageDefaults : IElarionPackageDefaults {
    /// <inheritdoc />
    public static void Register(IElarionBuilder elarion) {
        ArgumentNullException.ThrowIfNull(elarion);
        if (!elarion.Uses(ElarionCapability.AppPasswords)) return;

        // A store the host registered itself stays, whatever the database.
        if (elarion.Services.Any(static descriptor =>
                !descriptor.IsKeyedService && descriptor.ServiceType == typeof(IAppPasswordStore) && descriptor.ImplementationType != typeof(PostgreSqlAppPasswordStore)))
            elarion.Services.AddElarionAppPasswords();
        else if (elarion.Database is { Kind: ElarionDatabaseKind.PostgreSql })
            HostRegistrations.Keep(elarion.Services, static services => services.AddElarionPostgreSqlAppPasswords(),
                typeof(IServiceAccountStore));
    }
}
