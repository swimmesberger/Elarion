using System.Net;
using System.Net.Http.Json;
using Elarion.Migrations;
using Acme.Module.Contract;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Acme.Module.Tests;

/// <summary>
/// The install test: the module, composed alone into its reference host with stub ports, migrates a fresh PostgreSQL,
/// starts, and passes its own tests, through its handlers and over HTTP. The tests skip without a container runtime.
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

    [Fact]
    public async Task AnItem_IsAddedAndListed_OverHttp() {
        host.SkipWhenUnavailable();
        // A request over HTTP commits: the test starts from emptied tables, and the next test scope resets.
        await host.ResetAsync(Ct);
        using var client = host.CreateClient(ReferenceHost.Admin);

        var added = await client.PostAsJsonAsync("/template-module/items", new AddItemCommand("lamp", "ada"), Ct);
        var listed = await client.GetFromJsonAsync<ItemList>("/template-module/items/ada", Ct);

        Assert.Equal(HttpStatusCode.OK, added.StatusCode);
        Assert.Equal("lamp", (await added.Content.ReadFromJsonAsync<Item>(Ct))?.Name);
        Assert.Equal(["lamp"], listed?.Items.Select(static item => item.Name));
    }

    [Fact]
    public async Task AnAnonymousCaller_IsRefused_OverHttp() {
        host.SkipWhenUnavailable();
        await host.ResetAsync(Ct);
        using var client = host.CreateClient();

        var added = await client.PostAsJsonAsync("/template-module/items", new AddItemCommand("lamp", "ada"), Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, added.StatusCode);
    }
}
