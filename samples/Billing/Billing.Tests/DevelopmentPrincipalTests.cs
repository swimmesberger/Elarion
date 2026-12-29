using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Elarion.AspNetCore.ProxyIdentity;
using Xunit;

namespace Billing.Tests;

/// <summary>
/// The host's development principal: in Development an unauthenticated request is signed in as an administrator, or with
/// the roles its <c>X-Elarion-Dev-Roles</c> header lists, comma-separated, which then hold only what the host grants
/// them. Outside Development nobody is signed in, header or not. Against real PostgreSQL; the tests skip without a container runtime.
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
    public async Task TheHeaderListsTheRoles_WhichHoldOnlyWhatTheHostGrantsThem() {
        host.SkipWhenUnavailable();
        await using var node = host.CreateHost(runWorker: false);
        using var client = node.CreateClient();
        client.DefaultRequestHeaders.Add(ProxyIdentityDefaults.DevelopmentRolesHeader, "employee, support,employee");

        var user = await SessionUserAsync(client);
        using var clients = await client.PostAsync("/rpc/clients.list", EmptyBody(), Ct);

        Roles(user).Should().BeEquivalentTo("employee", "support");
        clients.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task OutsideDevelopment_TheHeaderSignsNobodyIn() {
        host.SkipWhenUnavailable();
        await using var node = host.CreateHost(runWorker: false,
            // Outside Development a host names its mail service and the master key of its key ring, or it does not start.
            settings: new Dictionary<string, string> {
                ["environment"] = "Production", ["Elarion:Mail:Service"] = "Capture", ["Elarion:KeyRing:MasterKey"] = NewMasterKey()
            });
        using var client = node.CreateClient();
        client.DefaultRequestHeaders.Add(ProxyIdentityDefaults.DevelopmentRolesHeader, "admin");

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

    // As the host's command 'key-ring new-master-key' makes one: 32 random bytes and four of their checksum.
    private static string NewMasterKey() {
        var secret = RandomNumberGenerator.GetBytes(32);
        return "elmk1_" + Base64Url.EncodeToString([.. secret, .. SHA256.HashData(secret).AsSpan(0, 4)]);
    }

    private static StringContent EmptyBody() {
        return new StringContent("{}", Encoding.UTF8, "application/json");
    }

    private static string[] Roles(JsonElement user) {
        return user.GetProperty("roles").EnumerateArray().Select(static role => role.GetString()!).ToArray();
    }
}
