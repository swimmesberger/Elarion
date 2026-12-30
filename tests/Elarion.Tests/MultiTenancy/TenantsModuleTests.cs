using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Sql.Sqlite;
using Elarion.Sql.Tenancy;
using Elarion.Sql.Tenancy.Operations;
using Elarion.Tests.Authorization;
using Elarion.Tests.SqlTenancy;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.MultiTenancy;

/// <summary>ADR-0327: the operations with which the people who run the whole application manage its tenants.</summary>
public sealed class TenantsModuleTests : IAsyncLifetime {
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "elarion_tenants_module_" + Guid.CreateVersion7().ToString("N"));
    private string _role = "operator";
    private TenantHost _host = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() {
        Directory.CreateDirectory(_directory);
        _host = TenantHost.Create(services => {
            services.AddLogging();
            services.AddElarionTenantStores(SqliteTenantStores.In($"Data Source={Path.Combine(_directory, "app.db")}", _directory));
            TenantsModuleElarionModuleServices.ConfigureDefaultServices(services);
            services.AddElarionAuthorization(static options =>
                options.GrantAllToAuthenticated().Grant("operator", TenancyPermissions.WholeApplication));
            services.AddScoped<ICurrentUser>(provider => new FakeCurrentUser {
                IsAuthenticated = true, Roles = [_role], Grants = provider.GetRequiredService<IPermissionGrants>()
            });
        });
        await _host.MigrateAsync(Ct);
    }

    public async ValueTask DisposeAsync() {
        await _host.DisposeAsync();
        Directory.Delete(_directory, true);
    }

    [Fact]
    public async Task ATenant_IsCreatedSuspendedAndLetBackIn() {
        var created = await CallAsync<CreateTenant, TenantSummary>(new CreateTenant { Id = "acme", Name = " Acme " });
        Assert.Equal(("acme", "Acme", TenantState.Active, false), Of(created.Value));
        Assert.NotEmpty(await _host.ContactsAsync("acme", Ct));

        var suspended = await CallAsync<SuspendTenant, TenantSummary>(new SuspendTenant { Id = "acme" });
        Assert.Equal(TenantState.Suspended, suspended.Value.State);
        await Assert.ThrowsAsync<TenantStoreUnavailableException>(() => _host.ContactsAsync("acme", Ct));

        var activated = await CallAsync<ActivateTenant, TenantSummary>(new ActivateTenant { Id = "acme" });
        Assert.Equal(TenantState.Active, activated.Value.State);
        Assert.NotEmpty(await _host.ContactsAsync("acme", Ct));

        Assert.True((await CallAsync<MigrateTenant, TenantSummary>(new MigrateTenant { Id = "acme" })).IsSuccess);
        var list = await CallAsync<ListTenants, TenantList>(new ListTenants());
        Assert.Equal(("acme", "Acme", TenantState.Active, false), Of(Assert.Single(list.Value.Tenants)));
    }

    [Fact]
    public async Task AnIdThatIsTaken_IsRefused_AlsoThatOfAnErasedTenant() {
        await _host.Stores.ProvisionAsync("acme", cancellationToken: Ct);
        Assert.Equal(TenantsErrors.Exists, (await CallAsync<CreateTenant, TenantSummary>(new CreateTenant { Id = "acme" })).Error.Code);

        await _host.Stores.EraseAsync("acme", Ct);

        Assert.Equal(TenantsErrors.Exists, (await CallAsync<CreateTenant, TenantSummary>(new CreateTenant { Id = "acme" })).Error.Code);
        Assert.Equal(TenantsErrors.WrongState, (await CallAsync<ActivateTenant, TenantSummary>(new ActivateTenant { Id = "acme" })).Error.Code);
    }

    [Fact]
    public async Task WhatNamesNoTenant_IsRefusedByItsCode() {
        Assert.Equal(TenantsErrors.InvalidRequest, (await CallAsync<CreateTenant, TenantSummary>(new CreateTenant { Id = "No Id!" })).Error.Code);
        Assert.Equal(TenantsErrors.InvalidRequest,
            (await CallAsync<CreateTenant, TenantSummary>(new CreateTenant { Id = "acme", Name = new string('a', 201) })).Error.Code);
        Assert.Equal(TenantsErrors.NotFound, (await CallAsync<SuspendTenant, TenantSummary>(new SuspendTenant { Id = "ghost" })).Error.Code);
        Assert.Empty((await CallAsync<ListTenants, TenantList>(new ListTenants())).Value.Tenants);
    }

    [Fact]
    public async Task WhoHoldsEveryPermissionInATenant_ManagesNone() {
        await _host.Stores.ProvisionAsync("acme", cancellationToken: Ct);

        // An operator who entered a tenant is in it, and somebody who holds everything by a general grant is no operator.
        Assert.Equal(TenantsErrors.WholeApplicationRequired, (await CallAsync<ListTenants, TenantList>(new ListTenants(), "acme")).Error.Code);
        _role = "admin";
        Assert.Equal(TenantsErrors.WholeApplicationRequired, (await CallAsync<ListTenants, TenantList>(new ListTenants())).Error.Code);
        var suspend = await CallAsync<SuspendTenant, TenantSummary>(new SuspendTenant { Id = "acme" });
        Assert.Equal((ErrorKind.Forbidden, TenantsErrors.WholeApplicationRequired), (suspend.Error.Kind, suspend.Error.Code));
        Assert.Equal(TenantState.Active, (await _host.Catalog.FindAsync("acme", Ct))!.State);
    }

    private static (string, string?, TenantState, bool) Of(TenantSummary tenant) {
        return (tenant.Id, tenant.Name, tenant.State, tenant.IsBehind);
    }

    private async Task<Result<TResponse>> CallAsync<TRequest, TResponse>(TRequest request, string? tenant = null) {
        await using var scope = _host.Enter(tenant);
        return await scope.ServiceProvider.GetRequiredService<IHandler<TRequest, Result<TResponse>>>().HandleAsync(request, Ct);
    }
}
