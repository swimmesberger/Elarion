using Elarion.Migrations;
using Acme.Module.Contract;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acme.Module.Tests;

/// <summary>
/// The install test: the module, composed alone into its reference host with stub ports, migrates a fresh PostgreSQL,
/// starts, and passes its own tests. The tests skip without a container runtime.
/// </summary>
public sealed class InstallTests(ReferenceHost host) : IClassFixture<ReferenceHost> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheModule_MigratesAFreshDatabase_InItsOwnStream() {
        host.SkipWhenUnavailable();

        var validation = await host.Services.GetRequiredService<IMigrationRunner>().ValidateAsync(Ct);

        Assert.True(validation.IsValid);
        Assert.Empty(validation.Pending);
    }

    [Fact]
    public async Task AnItem_IsAdded_AndListed() {
        host.SkipWhenUnavailable();
        await using var scope = await host.BeginScopeAsync(ReferenceHost.Admin, Ct);

        var added = await scope.SendAsync<AddItemCommand, Item>(new AddItemCommand("lamp", "ada"), Ct);
        var listed = await scope.SendAsync<ListItemsQuery, ItemList>(new ListItemsQuery("ada"), Ct);

        Assert.True(added.IsSuccess);
        Assert.True(listed.IsSuccess);
        Assert.Equal(["lamp"], listed.Value.Items.Select(static item => item.Name));
    }   // rolled back

    [Fact]
    public async Task AnOwnerTheDirectoryDoesNotKnow_IsRefused() {
        host.SkipWhenUnavailable();
        await using var scope = await host.BeginScopeAsync(ReferenceHost.Admin, Ct);

        var added = await scope.SendAsync<AddItemCommand, Item>(new AddItemCommand("lamp", "nobody"), Ct);

        Assert.False(added.IsSuccess);
    }

    [Fact]
    public async Task ACallerWithoutThePermission_IsRefused() {
        host.SkipWhenUnavailable();
        await using var scope = await host.BeginScopeAsync(cancellationToken: Ct);

        var added = await scope.SendAsync<AddItemCommand, Item>(new AddItemCommand("lamp", "ada"), Ct);

        Assert.False(added.IsSuccess, "an anonymous caller holds no permission");
    }
}
