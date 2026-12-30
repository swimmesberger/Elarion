using System.Security.Claims;
using System.Text.Json;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Hosting;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Serialization;
using Elarion.AspNetCore;
using Elarion.AspNetCore.Identity;
using Elarion.Hosting;
using Elarion.Sql.Sqlite;
using Elarion.Sql.Tenancy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Elarion.Tests.MultiTenancy;

/// <summary>
/// An operation runs in the HTTP request scope, which the application's own middleware shares. Regression for a request
/// whose middleware, ahead of <c>UseElarion()</c>, provisioned its user through tenant-scoped state before the tenant
/// claim existed: the tenant context cached "no tenant", and every operation of that request ran without one.
/// </summary>
public sealed class RequestScopeTenantTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AMiddlewareAheadOfUseElarion_ReadingTheTenantBeforeTheClaimExists_LeavesTheOperationItsTenant() {
        string? seenByMiddleware = "unread";
        await using var app = WebHost();
        app.Use((context, next) => {
            // What a statement of the session does when the middleware provisions the user.
            seenByMiddleware = context.RequestServices.GetRequiredService<ITenantContext>().TenantId;
            // The tenant claim appears only afterwards (claims transformation, the provisioned membership).
            context.User = Principal("ada", "tenant-a");
            return next(context);
        });
        app.UseElarion();
        app.MapElarion();
        await app.StartAsync(Ct);

        var tenant = await CallAsync(app);

        seenByMiddleware.Should().BeNull();
        tenant.Should().Be("tenant-a");
        await app.StopAsync(Ct);
    }

    [Fact]
    public async Task ATenantFoundOnce_IsTheTenantOfTheWholeRequest() {
        var resolver = new CountingResolver();
        await using var app = WebHost(resolver);
        app.Use((context, next) => {
            context.User = Principal("ada", "tenant-a");
            return next(context);
        });
        app.UseElarion();
        app.Use((context, next) => {
            context.RequestServices.GetRequiredService<ITenantContext>().TenantId.Should().Be("tenant-a");
            return next(context);
        });
        app.MapElarion();
        await app.StartAsync(Ct);

        var tenant = await CallAsync(app);

        tenant.Should().Be("tenant-a");
        resolver.Calls.Should().Be(1, "the tenant the middleware found is the request's, not resolved again");
        await app.StopAsync(Ct);
    }

    [Fact]
    public async Task ADifferentPrincipalSeededIntoTheRequest_GetsItsOwnTenant() {
        await using var app = WebHost();
        app.Use((context, next) => {
            context.User = Principal("browser-user", "tenant-a");
            return next(context);
        });
        app.UseElarion();
        app.Use((context, next) => {
            context.RequestServices.GetRequiredService<ITenantContext>().TenantId.Should().Be("tenant-a");
            // A route group that authenticates with its own scheme seeds its caller over the one UseElarion saw.
            context.User = Principal("app-password-user", "tenant-b");
            context.SeedElarionCurrentUser();
            return next(context);
        });
        app.MapElarion();
        await app.StartAsync(Ct);

        var tenant = await CallAsync(app);

        tenant.Should().Be("tenant-b");
        await app.StopAsync(Ct);
    }

    private static async Task<string?> CallAsync(WebApplication app) {
        using var client = new HttpClient { BaseAddress = Address(app) };
        using var response = await client.PostAsync("/rpc/tenancy.current",
            new StringContent("{}", System.Text.Encoding.UTF8, "application/json"), Ct);
        response.EnsureSuccessStatusCode();
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        return body.RootElement.GetProperty("tenantId").GetString();
    }

    private static ClaimsPrincipal Principal(string user, string tenant) {
        return new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", user), new Claim("tenant", tenant)], "Test"));
    }

    // A web host composed like a generated one: an in-memory database, tenant scoping, and one operation that answers
    // the tenant in scope.
    private static WebApplication WebHost(ITenantResolver? resolver = null) {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        ElarionComposition.Compose(builder, static e => e.UseInMemory(), e => {
            e.Services.AddSingleton(new ElarionCapabilityUse {
                Capability = ElarionCapability.Rpc, Module = "Tenancy", Handler = "CurrentTenant"
            });
            e.Services.ConfigureElarionJson(static o => o.EnableReflectionFallback = true);
            e.Services.AddSingleton(new OperationDispatcher()
                .MapDelegate<CurrentTenantQuery, CurrentTenantResponse>("tenancy.current",
                    static (_, services, _) => ValueTask.FromResult(Result<CurrentTenantResponse>.Success(
                        new CurrentTenantResponse(services.GetRequiredService<ITenantContext>().TenantId))),
                    OperationTransports.Rpc)
                .Freeze());
            // The modules' routes, as the generated bootstrapper hands them to MapElarion; this module has none.
            e.Services.AddSingleton(new ElarionEndpointMap(static (endpoints, _) => endpoints.MapGroup(string.Empty)));
            if (resolver is not null)
                e.Services.AddScoped(_ => resolver);
            // Nothing asks for a database, so the stores are named and never opened.
            e.Services.AddElarionTenantStores(SqliteTenantStores.In("Data Source=unused.db", Path.GetTempPath()));
            AspNetCorePackageDefaults.Register(e);
        }, static (services, validate) =>
            services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = validate, ValidateOnBuild = validate }));
        return builder.Build();
    }

    private static Uri Address(WebApplication app) {
        return new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First());
    }

    public sealed record CurrentTenantQuery;

    public sealed record CurrentTenantResponse(string? TenantId);

    // Counts how often the request asks for its tenant; answers the claim resolver's way.
    private sealed class CountingResolver : ITenantResolver {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public string? Resolve() {
            Interlocked.Increment(ref _calls);
            return "tenant-a";
        }
    }
}
