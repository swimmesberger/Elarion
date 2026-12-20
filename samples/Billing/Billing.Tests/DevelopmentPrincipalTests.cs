using System.Net;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Xunit;

namespace Billing.Tests;

/// <summary>
/// The host's development principal: in Development an unauthenticated request is signed in as an administrator, or as
/// the role its <c>X-Dev-Role</c> header names, which then holds only what the host grants that role. Outside
/// Development nobody is signed in, header or not. Against real PostgreSQL; the tests skip without a container runtime.
/// </summary>
[Trait("Category", "Integration")]
public sealed class DevelopmentPrincipalTests(BillingHost host) : IClassFixture<BillingHost> {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task WithoutTheHeader_TheDevelopmentPrincipalIsAnAdministrator() {
        host.SkipWhenUnavailable();
        await using var node = host.CreateHost(runWorker: false);
        using var client = node.CreateClient();

        var user = await SessionUserAsync(client);

        user.GetProperty("isAuthenticated").GetBoolean().Should().BeTrue();
        Roles(user).Should().Equal("admin");
    }

    [Fact]
    public async Task TheHeaderNamesTheRole_WhichHoldsOnlyWhatTheHostGrantsIt() {
        host.SkipWhenUnavailable();
        await using var node = host.CreateHost(runWorker: false);
        using var client = node.CreateClient();
        client.DefaultRequestHeaders.Add("X-Dev-Role", "employee");

        var user = await SessionUserAsync(client);
        using var clients = await client.PostAsync("/rpc/clients.list", EmptyBody(), Ct);

        Roles(user).Should().Equal("employee");
        clients.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task OutsideDevelopment_TheHeaderSignsNobodyIn() {
        host.SkipWhenUnavailable();
        await using var node = host.CreateHost(runWorker: false,
            settings: new Dictionary<string, string> { ["environment"] = "Production" });
        using var client = node.CreateClient();
        client.DefaultRequestHeaders.Add("X-Dev-Role", "admin");

        var user = await SessionUserAsync(client);
        using var clients = await client.PostAsync("/rpc/clients.list", EmptyBody(), Ct);

        user.GetProperty("isAuthenticated").GetBoolean().Should().BeFalse();
        Roles(user).Should().BeEmpty();
        clients.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    private static async Task<JsonElement> SessionUserAsync(HttpClient client) {
        using var response = await client.GetAsync("/session", Ct);
        response.EnsureSuccessStatusCode();
        using var session = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        return session.RootElement.GetProperty("user").Clone();
    }

    private static StringContent EmptyBody() {
        return new StringContent("{}", Encoding.UTF8, "application/json");
    }

    private static string[] Roles(JsonElement user) {
        return user.GetProperty("roles").EnumerateArray().Select(static role => role.GetString()!).ToArray();
    }
}
