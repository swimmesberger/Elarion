using Elarion.Abstractions.Coordination;
using Elarion.Coordination.PostgreSql;
using Elarion.Coordination.PostgreSql.Migrations;
using Elarion.Migrations;
using Elarion.Sql.Stores;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// A registration extension lives in the namespace of the type it extends (ADR-0189).
// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Registers PostgreSQL role leases (ADR-0049).</summary>
public static class RoleLeaseServiceCollectionExtensions {
    /// <summary>
    /// Registers one heartbeat-renewed role lease: an <see cref="IRoleLease"/> keyed by
    /// <see cref="RoleLeaseOptions.RoleName"/> plus its renewal hosted service. Call once per role.
    /// The host registers its PostgreSQL database for the SQL session (<c>AddElarionPostgreSql</c>), with or without
    /// EF Core, and runs the migration plan (<c>AddElarionMigrations</c>): the call registers the migration stream
    /// <c>Elarion.Coordination</c>, which creates <c>elarion_role_leases</c>.
    /// </summary>
    public static IServiceCollection AddElarionPostgreSqlRoleLease(
        this IServiceCollection services,
        Action<RoleLeaseOptions> configure) {
        ArgumentNullException.ThrowIfNull(configure);
        var options = new RoleLeaseOptions();
        configure(options);
        return services.AddElarionPostgreSqlRoleLease(options);
    }

    /// <summary>Registers one heartbeat-renewed role lease from pre-built options.</summary>
    public static IServiceCollection AddElarionPostgreSqlRoleLease(
        this IServiceCollection services,
        RoleLeaseOptions options) {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.RoleName);
        if (options.RoleName.Length > RoleLeaseOptions.MaximumRoleNameLength)
            throw new ArgumentException(
                $"Role name '{options.RoleName}' is {options.RoleName.Length} characters; PostgreSQL role names must be "
                + $"at most {RoleLeaseOptions.MaximumRoleNameLength} characters.",
                nameof(options));

        if (options.LeaseDuration <= options.RenewInterval + options.HeldSafetyMargin)
            throw new ArgumentException(
                $"RoleLeaseOptions.LeaseDuration for role '{options.RoleName}' must exceed RenewInterval + "
                + "HeldSafetyMargin, or the holder would flap between renewals.");

        // Two leases for one role in one process would compete against themselves (distinct random
        // InstanceIds) — a wiring bug, surfaced at registration.
        if (services.Any(descriptor => descriptor.ServiceType == typeof(IRoleLease)
                                       && descriptor.IsKeyedService
                                       && Equals(descriptor.ServiceKey, options.RoleName)))
            throw new InvalidOperationException(
                $"A role lease for '{options.RoleName}' is already registered; register each role once.");

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<RoleLeaseRegistry>();
        services.TryAddSingleton<IRoleLeaseRegistry>(serviceProvider =>
            serviceProvider.GetRequiredService<RoleLeaseRegistry>());
        services.AddKeyedSingleton<IRoleLease>(options.RoleName, (serviceProvider, _) => {
            var lease = new PostgreSqlRoleLease(
                serviceProvider.GetRequiredService<IServiceScopeFactory>(),
                options,
                serviceProvider.GetRequiredService<TimeProvider>(),
                serviceProvider.GetRequiredService<ILogger<PostgreSqlRoleLease>>());
            serviceProvider.GetRequiredService<RoleLeaseRegistry>().Add(lease);
            return lease;
        });
        services.AddSingleton<IHostedService>(serviceProvider => new RoleLeaseHeartbeatService(
            (PostgreSqlRoleLease)serviceProvider.GetRequiredKeyedService<IRoleLease>(options.RoleName),
            options,
            serviceProvider.GetRequiredService<TimeProvider>(),
            serviceProvider.GetRequiredService<ILogger<RoleLeaseHeartbeatService>>()));

        StoreDatabase.AddStream(services, RoleLeaseMigrations.Stream);
        services.AddCodeMigration<RoleLeasesTableMigration>();
        services.AddCodeMigration<DropHolderAddressMigration>();
        return services;
    }
}
