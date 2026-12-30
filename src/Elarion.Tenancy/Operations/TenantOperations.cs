using System.ComponentModel;
using Elarion.Abstractions;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Pipeline;

namespace Elarion.Sql.Tenancy.Operations;

/// <summary>A tenant of the application, as an operator sees it.</summary>
public sealed record TenantSummary {
    /// <summary>The tenant's id.</summary>
    public required string Id { get; init; }

    /// <summary>The name for people; <see langword="null"/> without one, and for an erased tenant.</summary>
    public string? Name { get; init; }

    /// <summary>Where the tenant is in its life.</summary>
    public required TenantState State { get; init; }

    /// <summary>
    /// Whether the tenant is active and still not served, because its store waits for the migration plan of the build
    /// (<c>tenants.migrate</c>).
    /// </summary>
    public required bool IsBehind { get; init; }

    /// <summary>When the tenant was created.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>When its state changed last.</summary>
    public required DateTimeOffset ChangedAt { get; init; }
}

/// <summary>Lists the tenants.</summary>
public sealed record ListTenants : IQuery;

/// <summary>The answer of <c>tenants.list</c>.</summary>
public sealed record TenantList {
    /// <summary>Every tenant, erased ones included, by id.</summary>
    public required IReadOnlyList<TenantSummary> Tenants { get; init; }
}

/// <summary>Lists every tenant with its state, erased ones included: an erased tenant's id is never given out again.</summary>
[Operation(TenantsModule.List, Transports = TenantsModule.Transports)]
[Description("Lists the tenants of the application by id, each with its name, its state and whether its store waits for a migration.")]
[ProducesError(TenantsErrors.WholeApplicationRequired, ErrorKind.Forbidden)]
internal sealed class ListTenantsHandler(TenantOperator tenants, IServiceProvider services)
    : IHandler<ListTenants, Result<TenantList>> {
    /// <inheritdoc />
    public async ValueTask<Result<TenantList>> HandleAsync(ListTenants query, CancellationToken ct) {
        if (TenantsModule.Refuse(services) is { } refused) return refused;

        return await tenants.ListAsync(ct).ConfigureAwait(false);
    }
}

/// <summary>Creates a tenant.</summary>
public sealed record CreateTenant : ICommand {
    /// <summary>The new tenant's id. It names the store and is never given out again.</summary>
    [Description("The new tenant's id: lowercase letters, digits, '-' and '_', at most 40 characters. It names the store and is never given out again.")]
    public required string Id { get; init; }

    /// <summary>A name for people.</summary>
    [Description("A name for people, at most 200 characters.")]
    public string? Name { get; init; }
}

/// <summary>
/// Creates a tenant with its store and answers it once it is served. A creation that failed half way is completed by the same call.
/// </summary>
[Operation(TenantsModule.Create, Transports = TenantsModule.Transports)]
[NoTransaction]
[Auditable(Resource = TenantsModule.Resource, RequiresTrail = false)]
[Description("Creates a tenant with a store of its own and answers it once it is served. Calling it again after a failure completes the creation.")]
[ProducesError(TenantsErrors.WholeApplicationRequired, ErrorKind.Forbidden)]
[ProducesError(TenantsErrors.InvalidRequest, ErrorKind.Validation)]
[ProducesError(TenantsErrors.Exists, ErrorKind.Conflict)]
internal sealed class CreateTenantHandler(TenantOperator tenants, IAuditScope audit, IServiceProvider services)
    : IHandler<CreateTenant, Result<TenantSummary>> {
    /// <inheritdoc />
    public async ValueTask<Result<TenantSummary>> HandleAsync(CreateTenant command, CancellationToken ct) {
        if (TenantsModule.Refuse(services) is { } refused) return refused;

        audit.SetResourceId(command.Id);
        return await tenants.CreateAsync(command.Id, command.Name, ct).ConfigureAwait(false);
    }
}

/// <summary>Suspends a tenant.</summary>
public sealed record SuspendTenant : ICommand {
    /// <summary>The tenant's id.</summary>
    [Description("The tenant's id.")]
    public required string Id { get; init; }
}

/// <summary>Stops serving a tenant on every node within seconds; its data stays. Suspending a suspended tenant changes nothing.</summary>
[Operation(TenantsModule.Suspend, Transports = TenantsModule.Transports)]
[NoTransaction]
[Auditable(Resource = TenantsModule.Resource, RequiresTrail = false)]
[Description("Stops serving a tenant: its people and devices are refused and its work stands still, and its data stays.")]
[ProducesError(TenantsErrors.WholeApplicationRequired, ErrorKind.Forbidden)]
[ProducesError(TenantsErrors.NotFound, ErrorKind.NotFound)]
[ProducesError(TenantsErrors.WrongState, ErrorKind.Conflict)]
internal sealed class SuspendTenantHandler(TenantOperator tenants, IAuditScope audit, IServiceProvider services)
    : IHandler<SuspendTenant, Result<TenantSummary>> {
    /// <inheritdoc />
    public async ValueTask<Result<TenantSummary>> HandleAsync(SuspendTenant command, CancellationToken ct) {
        if (TenantsModule.Refuse(services) is { } refused) return refused;

        audit.SetResourceId(command.Id);
        return await tenants.SuspendAsync(command.Id, ct).ConfigureAwait(false);
    }
}

/// <summary>Lets a suspended tenant back in.</summary>
public sealed record ActivateTenant : ICommand {
    /// <summary>The tenant's id.</summary>
    [Description("The tenant's id.")]
    public required string Id { get; init; }
}

/// <summary>Serves a suspended tenant again, after its store went through the migrations it missed.</summary>
[Operation(TenantsModule.Activate, Transports = TenantsModule.Transports)]
[NoTransaction]
[Auditable(Resource = TenantsModule.Resource, RequiresTrail = false)]
[Description("Serves a suspended tenant again, after its store went through the migrations it missed.")]
[ProducesError(TenantsErrors.WholeApplicationRequired, ErrorKind.Forbidden)]
[ProducesError(TenantsErrors.NotFound, ErrorKind.NotFound)]
[ProducesError(TenantsErrors.WrongState, ErrorKind.Conflict)]
internal sealed class ActivateTenantHandler(TenantOperator tenants, IAuditScope audit, IServiceProvider services)
    : IHandler<ActivateTenant, Result<TenantSummary>> {
    /// <inheritdoc />
    public async ValueTask<Result<TenantSummary>> HandleAsync(ActivateTenant command, CancellationToken ct) {
        if (TenantsModule.Refuse(services) is { } refused) return refused;

        audit.SetResourceId(command.Id);
        return await tenants.ActivateAsync(command.Id, ct).ConfigureAwait(false);
    }
}

/// <summary>Brings a tenant's store up to date.</summary>
public sealed record MigrateTenant : ICommand {
    /// <summary>The tenant's id.</summary>
    [Description("The tenant's id.")]
    public required string Id { get; init; }
}

/// <summary>
/// Runs the migration plan of the build on a tenant's store, for one that stayed behind because a step failed there. A store that is up to
/// date stays as it is.
/// </summary>
[Operation(TenantsModule.Migrate, Transports = TenantsModule.Transports)]
[NoTransaction]
[Auditable(Resource = TenantsModule.Resource, RequiresTrail = false)]
[Description("Runs the migrations that a tenant's store waits for. A store that is up to date stays as it is.")]
[ProducesError(TenantsErrors.WholeApplicationRequired, ErrorKind.Forbidden)]
[ProducesError(TenantsErrors.NotFound, ErrorKind.NotFound)]
[ProducesError(TenantsErrors.WrongState, ErrorKind.Conflict)]
internal sealed class MigrateTenantHandler(TenantOperator tenants, IAuditScope audit, IServiceProvider services)
    : IHandler<MigrateTenant, Result<TenantSummary>> {
    /// <inheritdoc />
    public async ValueTask<Result<TenantSummary>> HandleAsync(MigrateTenant command, CancellationToken ct) {
        if (TenantsModule.Refuse(services) is { } refused) return refused;

        audit.SetResourceId(command.Id);
        return await tenants.MigrateAsync(command.Id, ct).ConfigureAwait(false);
    }
}
