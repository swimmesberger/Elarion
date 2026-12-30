using Elarion;
using Elarion.AppPasswords;
using Elarion.AppPasswords.PostgreSql;
using Elarion.AppPasswords.PostgreSql.Migrations;
using Elarion.Migrations;
using Elarion.Sql.Stores;
using Microsoft.Extensions.DependencyInjection.Extensions;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Wires the durable app-password store on the SQL session (ADR-0111, ADR-0145).</summary>
public static class AppPasswordPostgreSqlServiceCollectionExtensions {
    /// <summary>
    /// Registers app passwords and service accounts (<c>AddElarionAppPasswords</c>) with the durable store and its
    /// migration stream <c>Elarion.AppPasswords</c>, which creates <c>elarion_app_passwords</c> and
    /// <c>elarion_service_accounts</c>.
    /// </summary>
    /// <remarks>
    /// The host registers its PostgreSQL database for the SQL session (<c>AddElarionPostgreSql</c>), with or without EF
    /// Core contexts on it, and runs the migration plan (<c>AddElarionMigrations</c>). The store works on a session of
    /// its own per call, outside the request's unit of work. The composition entry calls this on a host with PostgreSQL as soon
    /// as something uses app passwords or service accounts.
    /// </remarks>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">
    /// The options from code. The section <see cref="AppPasswordOptions.SectionName"/> of the host's configuration wins over them.
    /// </param>
    /// <returns>The same service collection for chaining.</returns>
    public static IServiceCollection AddElarionPostgreSqlAppPasswords(
        this IServiceCollection services, Action<AppPasswordOptions>? configure = null) {
        ArgumentNullException.ThrowIfNull(services);

        services.AddElarionAppPasswords(configure);
        services.RemoveAll<IAppPasswordStore>();
        services.AddSingleton<IAppPasswordStore, PostgreSqlAppPasswordStore>();
        services.RemoveAll<IServiceAccountStore>();
        services.AddSingleton<IServiceAccountStore, PostgreSqlServiceAccountStore>();

        StoreDatabase.AddStream(services, AppPasswordMigrations.Stream);
        services.AddCodeMigration<AppPasswordsTableMigration>();
        services.AddCodeMigration<AppPasswordsExpiryMigration>();
        services.AddCodeMigration<ServiceAccountsMigration>();
        services.AddCodeMigration<AppPasswordHolderMigration>();
        services.AddCodeMigration<ServiceAccountPermissionsMigration>();
        services.AddCodeMigration<ServiceAccountVersionMigration>();
        return services;
    }
}
