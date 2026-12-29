using Elarion.Abstractions;
using Elarion.Webhooks;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.Webhooks;

/// <summary>What a person may enter as an endpoint (spec 0159, FR-007, FR-008, FR-026, FR-027 and FR-031).</summary>
[Trait("Category", "Integration")]
public sealed class WebhookEndpointTests(WebhookFixture fixture) : IClassFixture<WebhookFixture> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("http://acme.example/", WebhookErrorCodes.InvalidUrl)]
    [InlineData("https://acme.example:8443/", WebhookErrorCodes.InvalidUrl)]
    [InlineData("https://10.0.0.5/", WebhookErrorCodes.InvalidUrl)]
    [InlineData("https://user:secret@acme.example/", WebhookErrorCodes.InvalidUrl)]
    [InlineData("https://acme.example/#part", WebhookErrorCodes.InvalidUrl)]
    [InlineData("acme.example", WebhookErrorCodes.InvalidUrl)]
    [InlineData("https://intranet.example/", WebhookErrorCodes.Address)]
    [InlineData("https://nowhere.example/", WebhookErrorCodes.Address)]
    public async Task Spec0159_FR026_FR027_AUrlThatMustNotBeCalled_IsRefusedWhenItIsEntered(string url, string code) {
        await using var test = await StartAsync();
        Assert.Equal(code, (await CreateAsync(test, url)).Error.Code);
        Assert.Equal(0, await test.CountAsync("SELECT count(*) FROM elarion_webhook_endpoints"));
    }

    [Fact]
    public async Task Spec0159_FR031_ANameOfTheInnerNetwork_AndOneThatIsNone_GetTheSameAnswer_AndOnlyTheLogTellsThemApart() {
        await using var test = await StartAsync();
        var inner = await CreateAsync(test, "https://intranet.example/");
        var none = await CreateAsync(test, "https://nowhere.example/");
        Assert.Equal(inner.Error, none.Error);
        Assert.Contains(test.Log, static line => line.Contains("intranet.example") && line.Contains("10.0.0.5"));
        Assert.Contains(test.Log, static line => line.Contains("nowhere.example") && line.Contains("not resolved"));
    }

    [Fact]
    public async Task Spec0159_FR007_AnEndpoint_HasADescription_AndEventTypesOfTheCatalogByTheirName() {
        await using var test = await StartAsync();
        Assert.Equal(WebhookErrorCodes.InvalidDescription, (await CreateAsync(test, description: " ")).Error.Code);
        Assert.Equal(WebhookErrorCodes.InvalidDescription, (await CreateAsync(test, description: new string('x', 201))).Error.Code);
        foreach (var types in new string[][] { [], ["*"], ["invoice.*"], ["invoice.paid", "invoice.gone"], ["Invoice.Paid"], ["webhook.test"] })
            Assert.Equal(WebhookErrorCodes.InvalidEventType, (await CreateAsync(test, types: types)).Error.Code);

        var created = (await CreateAsync(test, types: ["invoice.paid", "client.renamed", "invoice.paid"])).Value.Endpoint;
        Assert.Equal(["client.renamed", "invoice.paid"], (await test.EndpointAsync(created.Id)).EventTypes);
    }

    [Fact]
    public async Task Spec0159_FR008_ThereAreTwentyEndpointsAtMost_AlsoWhenTheyAreCreatedAtTheSameTime() {
        await using var test = await StartAsync();
        var results = await Task.WhenAll(Enumerable.Range(0, 25).Select(_ => CreateAsync(test)));
        Assert.Equal(20, results.Count(static result => result.IsSuccess));
        Assert.All(results.Where(static result => !result.IsSuccess), static result => Assert.Equal(WebhookErrorCodes.TooManyEndpoints, result.Error.Code));
    }

    [Fact]
    public async Task Spec0159_FR009_AChangeOfWhatWasNotSeen_IsRefused() {
        await using var test = await StartAsync();
        var seen = (await CreateAsync(test)).Value.Endpoint;
        Assert.True((await UpdateAsync("Another name")).IsSuccess);
        // The caller was allowed to change the endpoint with the event types it had, and nothing else.
        Assert.Equal(WebhookErrorCodes.Changed, (await UpdateAsync("A third one")).Error.Code);
        Assert.Equal(ErrorKind.Conflict, (await test.InScopeAsync(services => services.GetRequiredService<WebhookEndpoints>().RotateSecretAsync(seen, Ct))).Error.Kind);

        Task<Result<WebhookEndpointRow>> UpdateAsync(string description) {
            return test.InScopeAsync(services => services.GetRequiredService<WebhookEndpoints>()
                .UpdateAsync(seen, new WebhookEndpointInput(seen.Url, description, seen.EventTypes), Ct));
        }
    }

    private async Task<WebhookTestHost> StartAsync() {
        var test = await WebhookTestHost.StartAsync(fixture);
        test.Names.Addresses["intranet.example"] = "10.0.0.5";
        test.Names.Addresses["nowhere.example"] = null;
        return test;
    }

    private static Task<Result<WebhookEndpointWithSecret>> CreateAsync(WebhookTestHost test, string url = "https://acme.example/", string description = "Acme",
        string[]? types = null) {
        return test.InScopeAsync(services => services.GetRequiredService<WebhookEndpoints>()
            .CreateAsync(new WebhookEndpointInput(url, description, types ?? ["invoice.paid"]), Ct));
    }
}
