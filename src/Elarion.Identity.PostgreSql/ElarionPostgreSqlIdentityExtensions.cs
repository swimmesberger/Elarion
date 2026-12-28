using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Identity;
using Elarion.Identity.PostgreSql;
using Elarion.Identity.PostgreSql.Migrations;
using Elarion.Migrations;
using Elarion.Sql;
using Elarion.Sql.Stores;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection.Extensions;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Wires the ASP.NET Core Identity stores on the SQL session, and the directories over them (ADR-0288).</summary>
public static class ElarionPostgreSqlIdentityExtensions {
    /// <summary>
    /// Registers the user and role stores on the SQL session and their migration stream <c>Elarion.Identity</c>, which
    /// creates the Identity tables. No EF Core is involved.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The host registers its PostgreSQL database for the SQL session (<c>AddElarionPostgreSql</c>) and runs the migration
    /// plan (<c>AddElarionMigrations</c>). The stores work on the scope's session, so what a handler does through
    /// <c>UserManager</c> commits, or rolls back, with the rest of its unit of work.
    /// </para>
    /// <para>
    /// The user and role types are the application's own records: a <c>partial</c> class that derives from
    /// <see cref="IdentityUser{TKey}"/>, marked <c>[SqlRecord("users")]</c>. A property it adds is a column the application
    /// adds in a migration of its own. A record that does not map what the stores need is refused here.
    /// </para>
    /// </remarks>
    /// <param name="builder">The Identity builder, of <c>AddElarionIdentity</c>, <c>AddIdentity</c> or <c>AddIdentityCore</c> with <c>AddRoles</c>.</param>
    /// <param name="configure">Where the tables are and how they are named; the defaults are <c>users</c>, <c>roles</c>, … where the connection points.</param>
    /// <typeparam name="TUser">The application's user record.</typeparam>
    /// <typeparam name="TRole">The application's role record.</typeparam>
    /// <typeparam name="TKey">The type of their ids: <see cref="Guid"/>, <see cref="string"/>, <see cref="int"/> or <see cref="long"/>.</typeparam>
    /// <example>
    /// <code>
    /// [SqlRecord("users")]
    /// public sealed partial class ApplicationUser : IdentityUser&lt;Guid&gt; {
    ///     [SqlKey] public override Guid Id { get; set; }
    ///     public string? DisplayName { get; set; }
    /// }
    ///
    /// builder.Services
    ///     .AddElarionIdentity&lt;ApplicationUser, ApplicationRole&gt;()
    ///     .AddElarionPostgreSqlStores&lt;ApplicationUser, ApplicationRole, Guid&gt;();
    /// </code>
    /// </example>
    /// <exception cref="InvalidOperationException">
    /// A record does not map what the stores need, the builder is for other types, or stores are registered already.
    /// </exception>
    public static IdentityBuilder AddElarionPostgreSqlStores<TUser, TRole, TKey>(
        this IdentityBuilder builder,
        Action<PostgreSqlIdentityOptions>? configure = null)
        where TUser : IdentityUser<TKey>, ISqlRecord<TUser>
        where TRole : IdentityRole<TKey>, ISqlRecord<TRole>
        where TKey : IEquatable<TKey>, IParsable<TKey> {
        ArgumentNullException.ThrowIfNull(builder);
        if (builder.UserType != typeof(TUser) || builder.RoleType != typeof(TRole))
            throw new InvalidOperationException(
                $"Identity is registered for {builder.UserType.Name} and {builder.RoleType?.Name ?? "no role type"}, not for "
                + $"{typeof(TUser).Name} and {typeof(TRole).Name}.");

        var services = builder.Services;
        if (services.Any(static descriptor => descriptor.ServiceType == typeof(IUserStore<TUser>)))
            throw new InvalidOperationException(
                $"A user store for {typeof(TUser).Name} is registered already: register the EF Core stores or these, once.");

        var options = new PostgreSqlIdentityOptions();
        configure?.Invoke(options);
        var tables = IdentityTables.Create<TUser, TRole, TKey>(options);

        services.AddSingleton(tables);
        services.AddSingleton<IdentityRowUpdate<TUser>>();
        services.AddSingleton<IdentityRowUpdate<TRole>>();
        services.AddScoped<IdentitySession>();
        services.AddScoped<IUserStore<TUser>, PostgreSqlUserStore<TUser, TRole, TKey>>();
        services.AddScoped<IRoleStore<TRole>, PostgreSqlRoleStore<TRole, TKey>>();

        StoreDatabase.AddStream(services, IdentityMigrations.Stream(options.Store));
        services.AddCodeMigration<IdentityTablesMigration>();
        return builder;
    }

    /// <summary>
    /// Registers the scoped <see cref="IPeopleDirectory"/> over the Identity tables (ADR-0204): people are the Identity
    /// users, groups their roles. A directory the application registered itself is kept.
    /// </summary>
    /// <param name="services">The service collection, after <c>AddElarionPostgreSqlStores</c>.</param>
    /// <param name="name">
    /// A person's display name, as an expression over the columns of the user table; <see langword="null"/> names a person
    /// by its user name.
    /// </param>
    /// <example>
    /// <code>
    /// services.AddElarionPostgreSqlIdentityPeopleDirectory(new SqlStatement($"coalesce(display_name, user_name)"));
    /// </code>
    /// </example>
    /// <exception cref="NotSupportedException">
    /// The accounts are in the catalog (<see cref="MigrationStore.Catalog"/>), so a directory over them would name the
    /// people of every tenant in each of them.
    /// </exception>
    public static IServiceCollection AddElarionPostgreSqlIdentityPeopleDirectory(
        this IServiceCollection services,
        SqlStatement? name = null) {
        ArgumentNullException.ThrowIfNull(services);
        RequireTenantStore(services, nameof(IPeopleDirectory));

        if (services.Any(static descriptor =>
                descriptor.ServiceType == typeof(IPeopleDirectory) && !descriptor.IsKeyedService))
            return services;

        services.AddSingleton(new PeopleDirectoryName(name ?? new SqlStatement($"user_name")));
        services.AddScoped<IPeopleDirectory, PostgreSqlIdentityPeopleDirectory>();
        return services;
    }

    /// <summary>
    /// Registers the <see cref="ISqlPrincipalDirectory{TKey}"/> over the Identity tables, so that a statement can list the
    /// principals a row is visible to. A directory the application registered itself is kept.
    /// </summary>
    /// <param name="services">The service collection, after <c>AddElarionPostgreSqlStores</c>.</param>
    /// <typeparam name="TKey">The Identity key type.</typeparam>
    /// <exception cref="NotSupportedException">
    /// The accounts are in the catalog (<see cref="MigrationStore.Catalog"/>), which no statement on a tenant's rows can join.
    /// </exception>
    public static IServiceCollection AddElarionPostgreSqlIdentityPrincipalDirectory<TKey>(this IServiceCollection services)
        where TKey : notnull {
        ArgumentNullException.ThrowIfNull(services);
        var tables = RequireTenantStore(services, nameof(ISqlPrincipalDirectory<TKey>));
        if (tables.KeyType != typeof(TKey))
            throw new InvalidOperationException(
                $"The Identity stores are registered with {tables.KeyType.Name} ids, not {typeof(TKey).Name}.");

        // The grants are optional: a host without authorization has none.
        services.TryAddScoped<ISqlPrincipalDirectory<TKey>>(static provider => new PostgreSqlIdentityPrincipalDirectory<TKey>(
            provider.GetRequiredService<IdentityTables>(), provider.GetService<IPermissionGrants>()));
        return services;
    }

    private static IdentityTables RequireTenantStore(IServiceCollection services, string directory) {
        var tables = services
                         .Where(static descriptor => descriptor.ServiceType == typeof(IdentityTables))
                         .Select(static descriptor => (IdentityTables?)descriptor.ImplementationInstance)
                         .FirstOrDefault()
                     ?? throw new InvalidOperationException(
                         $"Call {nameof(AddElarionPostgreSqlStores)} before registering {directory} over the Identity tables.");
        if (tables.Options.Store is not MigrationStore.Catalog) return tables;

        throw new NotSupportedException(
            $"{directory} answers in the scope's tenant, and the Identity tables are in the catalog, which belongs to none. "
            + "Register a directory of the application's own over what it keeps about its members in each tenant's store.");
    }
}
