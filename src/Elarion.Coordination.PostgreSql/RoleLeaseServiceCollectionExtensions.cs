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
    /// Registers a fixed virtual partition backed by one PostgreSQL role lease per partition.
    /// Processes are not configured up front and may own any number of partitions.
    /// </summary>
    public static IServiceCollection AddElarionPostgreSqlRolePartition(
        this IServiceCollection services,
        Action<RolePartitionOptions> configure) {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        var options = new RolePartitionOptions { Name = string.Empty };
        configure(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Name);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.PartitionCount);
        if (options.Name.EndsWith(':'))
            throw new ArgumentException("Role partition names must not end with ':'.", nameof(configure));

        ValidateRoleName(GetPartitionRole(options.Name, options.PartitionCount - 1), nameof(configure));

        var instanceId = $"{Environment.MachineName}:{Guid.CreateVersion7():N}";
        for (var partition = 0; partition < options.PartitionCount; partition++) {
            var role = GetPartitionRole(options.Name, partition);
            var leaseOptions = new RoleLeaseOptions {
                RoleName = role,
                InstanceId = instanceId
            };
            options.ConfigureLease?.Invoke(leaseOptions);
            leaseOptions.RoleName = role;
            leaseOptions.InstanceId = instanceId;
            services.AddElarionPostgreSqlRoleLease(leaseOptions);
        }

        if (services.Any(descriptor => descriptor.ServiceType == typeof(IRolePartition)
                                       && descriptor.IsKeyedService
                                       && Equals(descriptor.ServiceKey, options.Name)))
            throw new InvalidOperationException($"A role partition named '{options.Name}' is already registered.");

        services.AddKeyedSingleton<IRolePartition>(options.Name, (serviceProvider, _) => {
            var leases = new IRoleLease[options.PartitionCount];
            for (var partition = 0; partition < leases.Length; partition++)
                leases[partition] = serviceProvider.GetRequiredKeyedService<IRoleLease>(
                    GetPartitionRole(options.Name, partition));

            return new PostgreSqlRolePartition(options.Name, leases);
        });
        return services;
    }

    /// <summary>Returns the stable role name for one partition.</summary>
    public static string GetPartitionRole(string name, int partition) {
        return $"{name}:partition-{partition}";
    }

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
        ValidateRoleName(options.RoleName, nameof(options));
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
                serviceProvider.GetRequiredService<ILogger<PostgreSqlRoleLease>>(),
                serviceProvider.GetService<IInstanceAddressProvider>());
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
        return services;
    }

    private static void ValidateRoleName(string roleName, string parameterName) {
        if (roleName.Length > RoleLeaseOptions.MaximumRoleNameLength)
            throw new ArgumentException(
                $"Role name '{roleName}' is {roleName.Length} characters; PostgreSQL role names must be "
                + $"at most {RoleLeaseOptions.MaximumRoleNameLength} characters.",
                parameterName);
    }
}
