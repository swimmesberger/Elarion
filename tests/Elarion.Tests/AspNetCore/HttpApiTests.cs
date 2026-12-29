using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Idempotency;
using Elarion.Abstractions.Pipeline;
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

    // Idempotent commands of an HTTP API whose name has an upper-case letter: the OpenAPI package names a document in lower case.
    private const string IdempotentSource =
        """
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Authorization;
        using Elarion.Abstractions.Idempotency;
        using Elarion.Abstractions.Modules;

        namespace Shop.Orders {
            [AppModule("Orders")]
            [HttpApi("Partners")]
            public static class OrdersModule { }

            public sealed record Done(string Code);

            [Operation(Transports = OperationTransports.None)]
            [HttpEndpoint("orders")]
            [AllowAnonymous]
            [Idempotent(Scope = IdempotencyScope.Global)]
            public sealed class PlaceOrder : IHandler<PlaceOrder.Command, Result<Done>> {
                public sealed record Command(string Code) : ICommand;
                public ValueTask<Result<Done>> HandleAsync(Command request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<Done>>(new Done(request.Code));
            }

            // Also an operation of the operation wire, so its route carries no HttpEndpointContract.
            [Operation(Transports = OperationTransports.Rpc)]
            [HttpEndpoint("cancellations")]
            [AllowAnonymous]
            [Idempotent(Scope = IdempotencyScope.Global)]
            public sealed class CancelOrder : IHandler<CancelOrder.Command, Result<Done>> {
                public sealed record Command(string Code) : ICommand;
                public ValueTask<Result<Done>> HandleAsync(Command request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<Done>>(new Done(request.Code));
            }

            [Operation(Transports = OperationTransports.None)]
            [HttpEndpoint("notes")]
            [AllowAnonymous]
            [Idempotent(Scope = IdempotencyScope.Global, KeyRequired = false)]
            public sealed class AddNote : IHandler<AddNote.Command, Result<Done>> {
                public sealed record Command(string Code) : ICommand;
                public ValueTask<Result<Done>> HandleAsync(Command request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<Done>>(new Done(request.Code));
            }

            // Carries the key in its body.
            [Operation(Transports = OperationTransports.None)]
            [HttpEndpoint("payments")]
            [AllowAnonymous]
            [Idempotent(Scope = IdempotencyScope.Global)]
            public sealed class PayOrder : IHandler<PayOrder.Command, Result<Done>> {
                public sealed record Command(string Code, string? IdempotencyKey) : ICommand, IIdempotentRequest;
                public ValueTask<Result<Done>> HandleAsync(Command request, CancellationToken ct) =>
                    ValueTask.FromResult<Result<Done>>(new Done(request.Code));
            }
        }
        """;

    private static readonly Lazy<Func<Action<WebApplicationBuilder>, WebApplication>> Idempotent =
        new(static () => CompiledWebApplication.Compile("HttpApiIdempotent", IdempotentSource, pipeline:
            """app.UseElarion(); app.UseElarionIdempotencyKey(); app.MapElarionHttpApi("Partners", "/partners"); app.MapElarion();"""));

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

    // An outsider writes the call by hand: the document of an HTTP API says what the server does with a call without the header.
    [Theory]
    [InlineData("orders", """{ "code": "A" }""", true)]
    [InlineData("cancellations", """{ "code": "A" }""", true)]
    [InlineData("notes", """{ "code": "A" }""", false)]
    [InlineData("payments", """{ "code": "A", "idempotencyKey": "in-the-body" }""", false)]
    public async Task TheDocumentOfAnHttpApi_RequiresTheIdempotencyKey_WhereTheServerRefusesACallWithoutIt(
        string route, string body, bool required) {
        await using var app = Idempotent.Value(static builder => builder.WebHost.UseTestServer());
        await app.StartAsync(Ct);
        using var client = app.GetTestClient();

        var document = JsonNode.Parse(await client.GetStringAsync("/openapi/partners.json", Ct))!;
        IsKeyRequired(document, $"/partners/{route}").Should().Be(required);

        var answer = await client.PostAsync($"/partners/{route}", Json(body), Ct);
        if (required) {
            answer.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await answer.Content.ReadAsStringAsync(Ct)).Should().Contain("\"code\":\"idempotency.key_required\"");
        }
        else {
            answer.StatusCode.Should().Be(HttpStatusCode.OK);
        }
    }

    // The application's own client adds the key to each call, so its caller need not write one.
    [Fact]
    public async Task TheDefaultDocument_KeepsTheIdempotencyKeyOptional() {
        await using var app = Idempotent.Value(static builder => builder.WebHost.UseTestServer());
        await app.StartAsync(Ct);
        using var client = app.GetTestClient();

        var document = JsonNode.Parse(await client.GetStringAsync("/openapi/v1.json", Ct))!;

        IsKeyRequired(document, "/rpc/orders.cancelOrder").Should().BeFalse();
    }

    // [Idempotent] on a query has no effect (ELIDEM002): the pipeline asks for no key, so the document requires none.
    [Fact]
    public async Task TheDocumentOfAnHttpApi_RequiresNoIdempotencyKey_OfAQuery() {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddElarionOpenApi("partners",
            static options => options.ShouldInclude = static description => description.GroupName == "partners");
        builder.Services.AddKeyedSingleton<HandlerMetadata>(typeof(FindOrder),
            new HandlerMetadata(typeof(FindOrderHandler), typeof(FindOrder), typeof(Result<string>)));
        await using var app = builder.Build();
        app.MapGet("/orders", static () => "A").WithGroupName("partners")
            .WithMetadata(new ElarionIdempotentEndpointMetadata(typeof(FindOrder)));
        app.MapOpenApi();
        await app.StartAsync(Ct);
        using var client = app.GetTestClient();

        var document = JsonNode.Parse(await client.GetStringAsync("/openapi/partners.json", Ct))!;

        IsKeyRequired(document, "/orders", "get").Should().BeFalse();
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

    private static StringContent Json(string body) {
        return new StringContent(body, Encoding.UTF8, "application/json");
    }

    private static bool IsKeyRequired(JsonNode document, string path, string method = "post") {
        var key = document["paths"]![path]![method]!["parameters"]!.AsArray()
            .Single(static parameter => parameter!["name"]!.GetValue<string>() == "Idempotency-Key")!;
        return key["required"]?.GetValue<bool>() ?? false;
    }

    private static IEnumerable<string> Paths(string document) {
        return JsonNode.Parse(document)!["paths"]!.AsObject().Select(static path => path.Key).ToList();
    }

    private sealed record FindOrder : IQuery;

    [Idempotent]
    private sealed class FindOrderHandler;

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
