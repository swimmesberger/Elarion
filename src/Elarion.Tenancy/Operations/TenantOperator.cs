using Elarion.Abstractions;

namespace Elarion.Sql.Tenancy.Operations;

/// <summary>What the module's operations do, with the refusals that a person reads in place of an exception.</summary>
internal sealed class TenantOperator(ITenantCatalog catalog, ITenantStores stores, TenantPlan plan) {
    public async Task<TenantList> ListAsync(CancellationToken ct) {
        return new TenantList { Tenants = [.. (await catalog.ListAsync(cancellationToken: ct).ConfigureAwait(false)).Select(Of)] };
    }

    public async Task<Result<TenantSummary>> CreateAsync(string id, string? name, CancellationToken ct) {
        try {
            TenantIds.Validate(id);
        }
        catch (ArgumentException ex) {
            return AppError.Validation(ex.Message, TenantsErrors.InvalidRequest);
        }

        if (name is { Length: > TenantsModule.MaxNameLength })
            return AppError.Validation($"A tenant's name has at most {TenantsModule.MaxNameLength} characters.", TenantsErrors.InvalidRequest);
        if (await catalog.FindAsync(id, ct).ConfigureAwait(false) is { State: not TenantState.Provisioning })
            return AppError.Conflict($"The id '{id}' is taken.", TenantsErrors.Exists);

        return Of(await stores.ProvisionAsync(id, string.IsNullOrWhiteSpace(name) ? null : name.Trim(), ct).ConfigureAwait(false));
    }

    public Task<Result<TenantSummary>> SuspendAsync(string id, CancellationToken ct) {
        return ChangeAsync(id, "suspended", static state => state is TenantState.Active or TenantState.Suspended,
            () => stores.SuspendAsync(id, ct), ct);
    }

    public Task<Result<TenantSummary>> ActivateAsync(string id, CancellationToken ct) {
        return ChangeAsync(id, "activated", static state => state is TenantState.Active or TenantState.Suspended,
            () => stores.ActivateAsync(id, ct), ct);
    }

    public Task<Result<TenantSummary>> MigrateAsync(string id, CancellationToken ct) {
        return ChangeAsync(id, "migrated", static state => state is TenantState.Active or TenantState.Suspended,
            () => stores.MigrateAsync(id, ct), ct);
    }

    private async Task<Result<TenantSummary>> ChangeAsync(
        string id, string change, Func<TenantState, bool> allowed, Func<Task> run, CancellationToken ct) {
        var tenant = string.IsNullOrWhiteSpace(id) ? null : await catalog.FindAsync(id, ct).ConfigureAwait(false);
        if (tenant is null) return AppError.NotFound($"The application has no tenant '{id}'.", TenantsErrors.NotFound);
        if (!allowed(tenant.State))
            return AppError.Conflict($"The tenant '{id}' is {tenant.State.ToString().ToLowerInvariant()} and cannot be {change}.",
                TenantsErrors.WrongState);

        await run().ConfigureAwait(false);
        return Of((await catalog.FindAsync(id, ct).ConfigureAwait(false))!);
    }

    private TenantSummary Of(TenantInfo tenant) {
        return new TenantSummary {
            Id = tenant.TenantId, Name = tenant.DisplayName, State = tenant.State,
            IsBehind = tenant.State == TenantState.Active && !tenant.Position.Covers(plan.Required),
            CreatedAt = tenant.CreatedAt, ChangedAt = tenant.ChangedAt
        };
    }
}
