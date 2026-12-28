using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Elarion.AspNetCore;
using Elarion.Schema;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Elarion.Tests.AspNetCore;

/// <summary>
/// HTTP APIs (spec 0076, ADR-0233), from <c>[HttpApi]</c> on a module or a handler to the routes, the start checks, the
/// OpenAPI documents and the exported schema of a running host, through the real generators.
/// </summary>
public sealed class HttpApiTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Source =
        """
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Authorization;
        using Elarion.Abstractions.Idempotency;
        using Elarion.Abstractions.Modules;
        using Microsoft.AspNetCore.Builder;
        using Microsoft.AspNetCore.Routing;

        namespace Shop.Billing {
            [AppModule("Billing")]
            [HttpApi("public")]
            public static class BillingModule { }

            public sealed record Invoice(int Id);

            [Operation(Transports = OperationTransports.None)]
            [HttpEndpoint("invoices/{id}")]
            [RequireAuthenticated]
            public sealed class GetInvoice : IHandler<GetInvoice.Query, Result<Invoice>> {
                public sealed record Query(int Id) : IQuery;
                public ValueTask<Result<Invoice>> HandleAsync(Query request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<Invoice>>(new Invoice(request.Id));
            }

            // Requires the permission named like it, which no caller of these tests holds.
            [Operation(Transports = OperationTransports.None)]
            [HttpEndpoint("invoices")]
            public sealed class ListInvoices : IHandler<ListInvoices.Query, Result<Invoice>> {
                public sealed record Query : IQuery;
                public ValueTask<Result<Invoice>> HandleAsync(Query request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<Invoice>>(new Invoice(0));
            }
        }

        namespace Shop.Shipping {
            [AppModule("Shipping")]
            [HttpApi("public")]
            public static class ShippingModule {
                public static IEndpointRouteBuilder ConfigureEndpointGroup(IEndpointRouteBuilder root) => root.MapGroup("/shipping");
            }

            public sealed record Parcel(string Code);

            [Operation(Transports = OperationTransports.None)]
            [HttpEndpoint("parcels")]
            [RequireAuthenticated]
            public sealed class ListParcels : IHandler<ListParcels.Query, Result<Parcel>> {
                public sealed record Query : IQuery;
                public ValueTask<Result<Parcel>> HandleAsync(Query request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<Parcel>>(new Parcel("P-1"));
            }

            // An operation of the application's own client as well.
            [Operation("shipping.sendParcel", Transports = OperationTransports.Rpc)]
            [HttpEndpoint("parcels")]
            [Idempotent]
            [RequireAuthenticated]
            public sealed class SendParcel : IHandler<SendParcel.Command, Result<Parcel>> {
                public sealed record Command(string Code) : ICommand;
                public ValueTask<Result<Parcel>> HandleAsync(Command request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<Parcel>>(new Parcel(request.Code));
            }
        }

        namespace Shop.Catalog {
            [AppModule("Catalog")]
            public static class CatalogModule { }

            public sealed record Product(string Name);

            [Operation(Transports = OperationTransports.None)]
            [HttpEndpoint("products")]
            [AllowAnonymous]
            public sealed class ListProducts : IHandler<ListProducts.Query, Result<Product>> {
                public sealed record Query : IQuery;
                public ValueTask<Result<Product>> HandleAsync(Query request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<Product>>(new Product("all"));
            }

            [Operation(Transports = OperationTransports.None)]
            [HttpEndpoint("products/featured")]
            [HttpApi("public")]
            [RequireAuthenticated]
            public sealed class ListFeatured : IHandler<ListFeatured.Query, Result<Product>> {
                public sealed record Query : IQuery;
                public ValueTask<Result<Product>> HandleAsync(Query request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<Product>>(new Product("featured"));
            }
        }
        """;

    private const string Pipeline =
        """
        app.UseAuthentication();
        app.UseElarion();
        app.UseAuthorization();
        app.MapElarionHttpApi("public", "/api/v1").RequireAuthorization("api");
        app.MapElarion();
        """;

    private static readonly Lazy<Func<Action<WebApplicationBuilder>, WebApplication>> Mapped =
        new(static () => CompiledWebApplication.Compile("HttpApi", Source, pipeline: Pipeline));

    private static readonly Lazy<Func<Action<WebApplicationBuilder>, WebApplication>> Unmapped =
        new(static () => CompiledWebApplication.Compile("HttpApiUnmapped", Source, pipeline: "app.UseElarion(); app.MapElarion();"));

    private static readonly Lazy<Func<Action<WebApplicationBuilder>, WebApplication>> Misspelled =
        new(static () => CompiledWebApplication.Compile("HttpApiMisspelled", Source,
            pipeline: """app.UseElarion(); app.MapElarionHttpApi("pubic", "/api/v1"); app.MapElarionHttpApi("public", "/api/v1"); app.MapElarion();"""));

    [Fact]
    public async Task Spec0076_AModulePublishesItsRoutesUnderAPrefixWithAPolicy() {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();

        var invoice = await SendAsync(client, "/api/v1/invoices/7", "api");
        invoice.StatusCode.Should().Be(HttpStatusCode.OK);
        (await invoice.Content.ReadAsStringAsync(Ct)).Should().Contain("\"id\":7");

        (await SendAsync(client, "/invoices/7", "api")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await SendAsync(client, "/api/v1/invoices/7", scope: null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await SendAsync(client, "/api/v1/invoices/7", "other")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Spec0076_FR008_TheHandlerPipelinesAuthorization_StillApplies() {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();

        var refused = await SendAsync(client, "/api/v1/invoices", "api");

        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await refused.Content.ReadAsStringAsync(Ct)).Should().Contain("\"code\":\"forbidden\"");
    }

    [Fact]
    public async Task Spec0076_OneHandlerOfAModuleIsPublished() {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();

        (await SendAsync(client, "/api/v1/products/featured", "api")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await SendAsync(client, "/products/featured", "api")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await SendAsync(client, "/products", scope: null)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await SendAsync(client, "/api/v1/products", "api")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Spec0076_TheModulesGroupHook_AppliesInsideTheApi() {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();

        (await SendAsync(client, "/api/v1/shipping/parcels", "api")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await SendAsync(client, "/shipping/parcels", "api")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Spec0076_EachHttpApiHasItsOwnDocument() {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();

        var api = Paths(await client.GetStringAsync("/openapi/public.json", Ct));
        api.Should().BeEquivalentTo(
            "/api/v1/invoices/{id}", "/api/v1/invoices", "/api/v1/shipping/parcels", "/api/v1/products/featured");

        var main = Paths(await client.GetStringAsync("/openapi/v1.json", Ct));
        main.Should().Contain("/products").And.NotContain(static path => path.StartsWith("/api/v1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Spec0076_FR013_TheExportedSchema_WritesTheMappedRoute() {
        await using var app = await StartAsync();

        var schema = JsonNode.Parse(OperationSchemaExporter.Generate(app.Services, new OperationSchemaExportOptions {
            HttpEndpoints = HttpEndpointContracts.Read(app)
        }))!;

        schema["endpoints"]!.AsObject().Select(static endpoint => endpoint.Value!["route"]!.GetValue<string>())
            .Should().Contain("/api/v1/invoices/{id}").And.Contain("/api/v1/shipping/parcels").And.Contain("/products");
    }

    // What others than the application's own client depend on: the routes of an HTTP API and its document. The build compares
    // them with the last release as an outsider sees them.
    [Fact]
    public async Task Spec0161_TheExportedSchemaAndTheDocuments_SayWhatBelongsToAnHttpApi() {
        await using var app = await StartAsync();

        var schema = JsonNode.Parse(OperationSchemaExporter.Generate(app.Services, new OperationSchemaExportOptions {
            HttpEndpoints = HttpEndpointContracts.Read(app)
        }))!;

        schema["endpoints"]!.AsObject().Where(static endpoint => endpoint.Value!["httpApi"]?.GetValue<string>() == "public")
            .Select(static endpoint => endpoint.Value!["route"]!.GetValue<string>()).Should().BeEquivalentTo(
                "/api/v1/invoices/{id}", "/api/v1/invoices", "/api/v1/shipping/parcels", "/api/v1/products/featured");
        // An operation that is a route of the HTTP API as well stays an operation of the client, and says whose it is besides.
        schema["methods"]!["shipping.sendParcel"]!["httpApi"]!.GetValue<string>().Should().Be("public");
        schema["endpoints"]!.AsObject().Should().NotContainKey("shipping.sendParcel");
        app.Services.GetServices<IBuildTimeDocument>().Where(static document => document.IsReleasedContract)
            .Select(static document => document.Path).Should().Equal("openapi/public.json");
    }

    // An outsider writes the call by hand, and the server refuses it without a key.
    [Fact]
    public async Task Spec0161_FR001_TheDocumentOfAnHttpApi_SaysThatTheIdempotencyKeyIsRequired() {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();

        var api = JsonNode.Parse(await client.GetStringAsync("/openapi/public.json", Ct))!;
        var main = JsonNode.Parse(await client.GetStringAsync("/openapi/v1.json", Ct))!;

        KeyOf(api, "/api/v1/shipping/parcels")!["required"]!.GetValue<bool>().Should().BeTrue();
        // The application's own client attaches the key to each call, so its caller need not write one.
        KeyOf(main, "/rpc/shipping.sendParcel")!["required"].Should().BeNull();

        static JsonNode? KeyOf(JsonNode document, string path) {
            return document["paths"]![path]!["post"]!["parameters"]!.AsArray()
                .Single(static parameter => parameter!["name"]!.GetValue<string>() == "Idempotency-Key");
        }
    }

    [Fact]
    public async Task Spec0076_ADeclaredHttpApiTheHostForgets_FailsTheStart() {
        await using var app = Unmapped.Value(Configure);

        var act = () => app.StartAsync(Ct);

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("*'public'*MapElarionHttpApi*");
    }

    [Fact]
    public void Spec0076_AnHttpApiNoHandlerDeclares_FailsTheStart() {
        var act = () => Misspelled.Value(Configure);

        act.Should().Throw<InvalidOperationException>().WithMessage("*\"pubic\"*'public'*");
    }

    private static async Task<WebApplication> StartAsync() {
        var app = Mapped.Value(Configure);
        await app.StartAsync(Ct);
        return app;
    }

    private static void Configure(WebApplicationBuilder builder) {
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication(ScopeHandler.Name)
            .AddScheme<AuthenticationSchemeOptions, ScopeHandler>(ScopeHandler.Name, null);
        builder.Services.AddAuthorization(static options =>
            options.AddPolicy("api", static policy => policy.RequireClaim("scope", "api")));
    }

    private static Task<HttpResponseMessage> SendAsync(HttpClient client, string path, string? scope) {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (scope is not null)
            request.Headers.Add(ScopeHandler.Header, scope);
        return client.SendAsync(request, Ct);
    }

    private static IEnumerable<string> Paths(string document) {
        return JsonNode.Parse(document)!["paths"]!.AsObject().Select(static path => path.Key).ToList();
    }

    // Authenticates a request that names its scope in a header, as a caller with that scope.
    private sealed class ScopeHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder) {
        public const string Name = "Scope";
        public const string Header = "X-Scope";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync() {
            if (!Request.Headers.TryGetValue(Header, out var scope))
                return Task.FromResult(AuthenticateResult.NoResult());

            var identity = new ClaimsIdentity([new Claim("sub", "caller"), new Claim("scope", scope.ToString())], Name);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Name)));
        }
    }
}
