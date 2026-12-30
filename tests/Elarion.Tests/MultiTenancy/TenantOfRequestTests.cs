using System.Net;
using System.Security.Claims;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Stores;
using Elarion.AspNetCore;
using Elarion.AspNetCore.Identity;
using Elarion.Hosting;
using Elarion.Migrations;
using Elarion.Sql.Sqlite;
using Elarion.Sql.Tenancy;
using Elarion.Tenancy.AspNetCore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Elarion.Tests.MultiTenancy;

/// <summary>ADR-0327: a request names its tenant before anybody is signed in, and a sign-in is worth something in its own tenant only.</summary>
public sealed class TenantOfRequestTests : IAsyncLifetime {
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "elarion_request_tenant_" + Guid.CreateVersion7().ToString("N"));
    private WebApplication _app = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() {
        Directory.CreateDirectory(_directory);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        ElarionComposition.Compose(builder, static e => e.UseInMemory(), e => {
            e.Services.AddElarionTenantStores(SqliteTenantStores.In($"Data Source={Path.Combine(_directory, "app.db")}", _directory));
            e.Services.AddElarionMigrations(static options => options.ApplyOnStartup = false);
            e.Services.AddElarionAuthorization(static options =>
                options.GrantAll("admin").Grant("operator", TenancyPermissions.WholeApplication));
            AspNetCorePackageDefaults.Register(e);
        }, static (services, validate) =>
            services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = validate, ValidateOnBuild = validate }));
        // Before the authentication: the application's own call is found all the same.
        builder.Services.AddElarionTenantOfRequest(TenantOfRequest.FirstOf(
            TenantOfRequest.Subdomain("example.com", "www"), TenantOfRequest.RouteValue(), TenantOfRequest.Header()));
        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie();
        _app = builder.Build();
        _app.UseElarionTenants();
        _app.UseAuthentication();

        _app.MapGet("/sign-in/{role}", static async (string role, HttpContext context) => {
            var identity = new ClaimsIdentity([new Claim("sub", "u-1"), new Claim(ClaimTypes.Role, role), new Claim("role", role)], "Test");
            await context.SignInAsync(new ClaimsPrincipal(identity));
        });
        _app.MapGet("/me", Me);
        _app.MapGet("/t/{tenant}/me", Me);
        _app.MapGet("/works-for", static (HttpContext context) => {
            context.SeedElarionCurrentUser();
            return context.RequestServices.GetRequiredService<IScopeStore>().CallerWorksForAllStores ? "all" : "one";
        });
        // A sign-in that carries the mark of a chosen tenant with a value of its own.
        _app.MapGet("/pretend", static async (HttpContext context) => await context.SignInAsync(new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("sub", "u-2"), new Claim("role", "operator"), new Claim("elarion:chosen-tenant", "acme")], "Test"))));
        await _app.Services.GetRequiredService<IMigrationRunner>().MigrateAsync(Ct);
        var stores = _app.Services.GetRequiredService<ITenantStores>();
        foreach (var tenant in new[] { "acme", "globex", "away" }) await stores.ProvisionAsync(tenant, cancellationToken: Ct);
        await stores.SuspendAsync("away", Ct);
        await _app.StartAsync(Ct);

        static string Me(HttpContext context) {
            context.SeedElarionCurrentUser();
            return $"{context.User.FindFirst("sub")?.Value ?? "nobody"} {StoreScope.In(context.RequestServices)}";
        }
    }

    public async ValueTask DisposeAsync() {
        await _app.DisposeAsync();
        Directory.Delete(_directory, true);
    }

    [Theory]
    [InlineData("acme.example.com", "/me", null, "acme")]
    [InlineData("ACME.example.com", "/me", null, "acme")]
    [InlineData("localhost", "/t/acme/me", null, "acme")]
    [InlineData("localhost", "/me", "acme", "acme")]
    [InlineData("acme.example.com", "/me", "globex", "acme")]
    [InlineData("www.example.com", "/me", null, null)]
    [InlineData("example.com", "/me", null, null)]
    [InlineData("a.acme.example.com", "/me", null, null)]
    [InlineData("acme.example.org", "/me", null, null)]
    public async Task ARequest_IsInTheTenantItNames_BeforeAnybodyIsSignedIn(string host, string path, string? header, string? tenant) {
        using var response = await GetAsync(host, path, header);

        Assert.Equal($"nobody {(tenant is null ? StoreScope.None : StoreScope.Of(tenant))}", await response.Content.ReadAsStringAsync(Ct));
    }

    [Theory]
    [InlineData("ghost")]
    [InlineData("..")]
    [InlineData("Not An Id")]
    public async Task ATenantNobodyHas_IsNotFound(string tenant) {
        using var response = await GetAsync("localhost", "/me", tenant);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task ASuspendedTenant_IsAnsweredWithAnotherTime() {
        using var response = await GetAsync("away.example.com", "/me");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(TimeSpan.FromMinutes(1), response.Headers.RetryAfter!.Delta);
    }

    [Fact]
    public async Task ASignInOfOneTenant_IsWorthNothingInAnother() {
        var cookie = await SignInAsync("acme.example.com", "admin");

        Assert.Equal($"u-1 {StoreScope.Of("acme")}", await MeAsync("acme.example.com", cookie));
        Assert.Equal($"nobody {StoreScope.Of("globex")}", await MeAsync("globex.example.com", cookie));
        // Where the request names none, the sign-in still knows its own.
        Assert.Equal($"u-1 {StoreScope.Of("acme")}", await MeAsync("www.example.com", cookie));
    }

    [Fact]
    public async Task AnOperatorOfATenant_StaysInThatTenant() {
        var cookie = await SignInAsync("acme.example.com", "operator");

        Assert.Equal($"nobody {StoreScope.Of("globex")}", await MeAsync("globex.example.com", cookie));
        Assert.Equal($"u-1 {StoreScope.Of("acme")}", await MeAsync("www.example.com", cookie));
    }

    [Fact]
    public async Task WhoWorksForTheWholeApplication_PicksTheTenantWithTheRequest() {
        var cookie = await SignInAsync("www.example.com", "operator");

        Assert.Equal($"u-1 {StoreScope.Own}", await MeAsync("www.example.com", cookie));
        Assert.Equal($"u-1 {StoreScope.Of("acme")}", await MeAsync("acme.example.com", cookie));
        Assert.Equal($"u-1 {StoreScope.Of("globex")}", await MeAsync("www.example.com", cookie, "globex"));
    }

    [Fact]
    public async Task WhoPickedTheTenant_IsToldApartFromItsOwnPeople() {
        var application = await SignInAsync("www.example.com", "operator");
        var ofTenant = await SignInAsync("acme.example.com", "operator");
        using var pretending = await GetAsync("acme.example.com", "/pretend");
        var pretended = Assert.Single(pretending.Headers.GetValues("Set-Cookie")).Split(';')[0];

        Assert.Equal("all", await TextAsync("www.example.com", "/works-for", application));
        Assert.Equal("all", await TextAsync("acme.example.com", "/works-for", application));
        Assert.Equal("one", await TextAsync("acme.example.com", "/works-for", ofTenant));
        Assert.Equal("one", await TextAsync("acme.example.com", "/works-for", pretended));
        Assert.Equal("one", await TextAsync("acme.example.com", "/works-for", null));
    }

    [Fact]
    public async Task AnAdministratorInNoTenant_ReachesNeitherATenantNorTheApplicationsOwnStore() {
        var cookie = await SignInAsync("www.example.com", "admin");

        Assert.Equal($"u-1 {StoreScope.None}", await MeAsync("www.example.com", cookie));
        Assert.Equal($"nobody {StoreScope.Of("acme")}", await MeAsync("acme.example.com", cookie));
    }

    [Fact]
    public void HowARequestNamesItsTenant_IsRegisteredOnce() {
        var services = new ServiceCollection();
        services.AddElarionTenantOfRequest(TenantOfRequest.Header());

        Assert.Throws<InvalidOperationException>(() => services.AddElarionTenantOfRequest(TenantOfRequest.Header()));
    }

    private async Task<string> SignInAsync(string host, string role) {
        using var response = await GetAsync(host, "/sign-in/" + role);
        response.EnsureSuccessStatusCode();
        return Assert.Single(response.Headers.GetValues("Set-Cookie")).Split(';')[0];
    }

    private async Task<string> MeAsync(string host, string cookie, string? header = null) {
        using var response = await GetAsync(host, "/me", header, cookie);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(Ct);
    }

    private async Task<string> TextAsync(string host, string path, string? cookie) {
        using var response = await GetAsync(host, path, null, cookie);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(Ct);
    }

    private async Task<HttpResponseMessage> GetAsync(string host, string path, string? header = null, string? cookie = null) {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"http://{host}{path}");
        if (header is not null) request.Headers.TryAddWithoutValidation(TenantOfRequest.DefaultHeader, header);
        if (cookie is not null) request.Headers.Add("Cookie", cookie);
        using var client = _app.GetTestClient();
        return await client.SendAsync(request, Ct);
    }
}
