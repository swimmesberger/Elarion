using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Serialization;
using Elarion.AppPasswords.AspNetCore;
using Elarion.AspNetCore;
using Elarion.AspNetCore.OpenApi;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.BearerToken;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Elarion.Tests.AspNetCore.OpenApi;

/// <summary>
/// Spec 0075 (ADR-0238): each operation in the OpenAPI document states the security requirement its handler's
/// declaration and its route's authorization decide, and the document lists the schemes those requirements name, each
/// described by its registered description or by its handler.
/// </summary>
public sealed partial class SecurityOpenApiTests {
    private const string ApiKeyScheme = "ApiKey";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public sealed record ReadInvoices(string? Number = null);

    public sealed record Invoice(string Number);

    [JsonSerializable(typeof(ReadInvoices))]
    [JsonSerializable(typeof(Invoice))]
    [JsonSerializable(typeof(JsonElement))]
    private sealed partial class SecurityJsonContext : JsonSerializerContext;

    [Fact]
    public async Task Spec0075_APublicApiOnJwtBearerTokens() {
        var (document, _) = await DocumentAsync(static builder =>
            builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer());

        var schemes = document.GetProperty("components").GetProperty("securitySchemes");
        schemes.EnumerateObject().Select(static scheme => scheme.Name).Should().Equal(JwtBearerDefaults.AuthenticationScheme);
        var bearer = schemes.GetProperty(JwtBearerDefaults.AuthenticationScheme);
        bearer.GetProperty("type").GetString().Should().Be("http");
        bearer.GetProperty("scheme").GetString().Should().Be("bearer");
        bearer.GetProperty("bearerFormat").GetString().Should().Be("JWT");
        // FR-011: the handler requires the permission invoices.read, and the requirement lists no scope for it.
        Security(Operation(document, "/rpc/invoices.read")).Should().Equal(Alternative(JwtBearerDefaults.AuthenticationScheme));
    }

    [Fact]
    public async Task Spec0075_FR003_AnOperationThatRequiresNothingHasNoRequirement() {
        var (document, _) = await DocumentAsync(static builder =>
            builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer());

        Operation(document, "/rpc/things.plain").TryGetProperty("security", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Spec0075_AnAnonymousHandlerStaysOpen() {
        var (document, _) = await DocumentAsync(
            static builder => builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(),
            static app => {
                var group = app.MapGroup("/api").RequireAuthorization();
                Route(group, "/status").AllowAnonymous();
                Route(group, "/orders");
            });

        Security(Operation(document, "/api/status")).Should().BeEmpty();
        Security(Operation(document, "/rpc/status.read")).Should().BeEmpty();
        Security(Operation(document, "/api/orders")).Should().Equal(Alternative(JwtBearerDefaults.AuthenticationScheme));
    }

    [Fact]
    public async Task Spec0075_ACookieForTheUiAndATokenForTheApi() {
        var (document, _) = await DocumentAsync(CookieAndToken, PublicApi);

        Security(Operation(document, "/api/invoices")).Should().Equal(Alternative(BearerTokenDefaults.AuthenticationScheme));
        var token = Scheme(document, BearerTokenDefaults.AuthenticationScheme);
        token.GetProperty("type").GetString().Should().Be("http");
        token.GetProperty("scheme").GetString().Should().Be("bearer");
        token.TryGetProperty("bearerFormat", out _).Should().BeFalse();

        // The operation wire falls back to the default scheme, the cookie, described by the cookie handler's cookie.
        Security(Operation(document, "/rpc/invoices.read"))
            .Should().Equal(Alternative(CookieAuthenticationDefaults.AuthenticationScheme));
        var cookie = Scheme(document, CookieAuthenticationDefaults.AuthenticationScheme);
        cookie.GetProperty("type").GetString().Should().Be("apiKey");
        cookie.GetProperty("in").GetString().Should().Be("cookie");
        cookie.GetProperty("name").GetString()
            .Should().Be(CookieAuthenticationDefaults.CookiePrefix + CookieAuthenticationDefaults.AuthenticationScheme);
    }

    [Fact]
    public async Task Spec0075_FR005_ASchemeNoOperationUsesIsNotListed() {
        var (document, _) = await DocumentAsync(CookieAndToken, PublicApi, operations: false);

        document.GetProperty("components").GetProperty("securitySchemes").EnumerateObject()
            .Select(static scheme => scheme.Name).Should().Equal(BearerTokenDefaults.AuthenticationScheme);
    }

    [Fact]
    public async Task Spec0075_FR007_AppPasswordsAreHttpBasic() {
        var (document, _) = await DocumentAsync(
            static builder => builder.Services.AddAuthentication()
                .AddElarionAppPasswordAuthentication(static options => options.Events.OnCreatePrincipal =
                    static _ => ValueTask.FromResult<ClaimsPrincipal?>(null)),
            static app => Route(app, "/calendar")
                .RequireAuthorization(static policy => policy
                    .AddAuthenticationSchemes(AppPasswordAuthenticationDefaults.AuthenticationScheme)
                    .RequireAuthenticatedUser()));

        Security(Operation(document, "/calendar")).Should().Equal(Alternative(AppPasswordAuthenticationDefaults.AuthenticationScheme));
        var basic = Scheme(document, AppPasswordAuthenticationDefaults.AuthenticationScheme);
        basic.GetProperty("type").GetString().Should().Be("http");
        basic.GetProperty("scheme").GetString().Should().Be("basic");
    }

    [Fact]
    public async Task Spec0081_FR013_ApiTokensAreHttpBearer_AndTheBrowsersSchemeStaysOutOfTheDocument() {
        var (document, warnings) = await DocumentAsync(static builder => builder.Services
            .AddAuthentication(ApiTokenAuthenticationDefaults.AuthenticationScheme)
            .AddCookie()
            .AddElarionApiTokenAuthentication(static options => {
                options.ForwardWithoutCredentialTo = CookieAuthenticationDefaults.AuthenticationScheme;
                options.Events.OnCreatePrincipal = static _ => ValueTask.FromResult<ClaimsPrincipal?>(null);
            }));

        // The default scheme decides the operation wire; the cookie it forwards to is the browser's, not the document's.
        Security(Operation(document, "/rpc/invoices.read"))
            .Should().Equal(Alternative(ApiTokenAuthenticationDefaults.AuthenticationScheme));
        var token = Scheme(document, ApiTokenAuthenticationDefaults.AuthenticationScheme);
        token.GetProperty("type").GetString().Should().Be("http");
        token.GetProperty("scheme").GetString().Should().Be("bearer");
        token.TryGetProperty("bearerFormat", out _).Should().BeFalse("an API token is opaque");
        document.GetProperty("components").GetProperty("securitySchemes").EnumerateObject()
            .Select(static scheme => scheme.Name).Should().Equal(ApiTokenAuthenticationDefaults.AuthenticationScheme);
        warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task Spec0075_ASchemeTheFrameworkDoesNotKnow_IsLeftOutWithAWarning() {
        var (document, warnings) = await DocumentAsync(TokenAndApiKey, ApiKeyOrToken);

        Security(Operation(document, "/api/keys")).Should().Equal(Alternative(JwtBearerDefaults.AuthenticationScheme));
        document.GetProperty("components").GetProperty("securitySchemes").TryGetProperty(ApiKeyScheme, out _)
            .Should().BeFalse();
        warnings.Should().ContainSingle().Which.Should().Contain($"'{ApiKeyScheme}'");
    }

    [Fact]
    public async Task Spec0075_ASchemeTheFrameworkDoesNotKnow_IsListedOnceTheHostDescribesIt() {
        var (document, warnings) = await DocumentAsync(
            static builder => {
                TokenAndApiKey(builder);
                builder.Services.AddSingleton(AuthenticationSchemeDescription.ApiKeyInHeader(ApiKeyScheme, "X-Api-Key"));
            },
            ApiKeyOrToken);

        Security(Operation(document, "/api/keys"))
            .Should().Equal(Alternative(ApiKeyScheme), Alternative(JwtBearerDefaults.AuthenticationScheme));
        var key = Scheme(document, ApiKeyScheme);
        key.GetProperty("type").GetString().Should().Be("apiKey");
        key.GetProperty("in").GetString().Should().Be("header");
        key.GetProperty("name").GetString().Should().Be("X-Api-Key");
        warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task Spec0075_FR008_AHostDescribesAnyScheme() {
        string[] names = ["Token", "Query", "Jar", "Pass"];
        var (document, _) = await DocumentAsync(
            builder => {
                var authentication = builder.Services.AddAuthentication();
                foreach (var name in names)
                    authentication.AddScheme<AuthenticationSchemeOptions, KeyHandler>(name, null);
                builder.Services.AddSingleton(AuthenticationSchemeDescription.Bearer("Token", "opaque") with {
                    Description = "A token of the identity provider."
                });
                builder.Services.AddSingleton(AuthenticationSchemeDescription.ApiKeyInQuery("Query", "key"));
                builder.Services.AddSingleton(AuthenticationSchemeDescription.ApiKeyInCookie("Jar", "jar"));
                builder.Services.AddSingleton(AuthenticationSchemeDescription.Basic("Pass"));
            },
            app => Route(app, "/any")
                .RequireAuthorization(policy => policy.AddAuthenticationSchemes(names).RequireAuthenticatedUser()),
            operations: false);

        Security(Operation(document, "/any")).Should().Equal(names.Select(Alternative));
        var token = Scheme(document, "Token");
        token.GetProperty("bearerFormat").GetString().Should().Be("opaque");
        token.GetProperty("description").GetString().Should().Be("A token of the identity provider.");
        Scheme(document, "Query").GetProperty("in").GetString().Should().Be("query");
        Scheme(document, "Query").GetProperty("name").GetString().Should().Be("key");
        Scheme(document, "Jar").GetProperty("in").GetString().Should().Be("cookie");
        Scheme(document, "Pass").GetProperty("scheme").GetString().Should().Be("basic");
    }

    [Fact]
    public async Task Spec0075_FR010_ASchemeNoClientSends_IsLeftOutWithoutAWarning() {
        var (document, warnings) = await DocumentAsync(
            static builder => builder.Services.AddElarionProxyIdentity(builder.Configuration, builder.Environment),
            environment: Environments.Development);

        Operation(document, "/rpc/invoices.read").TryGetProperty("security", out _).Should().BeFalse();
        document.GetProperty("components").TryGetProperty("securitySchemes", out _).Should().BeFalse();
        warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task Spec0075_FR002_TheFallbackPolicyRequiresACaller() {
        var (document, _) = await DocumentAsync(
            static builder => {
                builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();
                builder.Services.AddAuthorization(static options =>
                    options.FallbackPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());
            },
            static app => Route(app, "/plain"));

        Security(Operation(document, "/plain")).Should().Equal(Alternative(JwtBearerDefaults.AuthenticationScheme));
        Security(Operation(document, "/rpc/things.plain")).Should().Equal(Alternative(JwtBearerDefaults.AuthenticationScheme));
    }

    private static void CookieAndToken(WebApplicationBuilder builder) {
        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie().AddBearerToken();
    }

    private static void PublicApi(WebApplication app) {
        var api = app.MapGroup("/api").RequireAuthorization(static policy => policy
            .AddAuthenticationSchemes(BearerTokenDefaults.AuthenticationScheme)
            .RequireAuthenticatedUser());
        Route(api, "/invoices");
    }

    private static void TokenAndApiKey(WebApplicationBuilder builder) {
        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer()
            .AddScheme<AuthenticationSchemeOptions, KeyHandler>(ApiKeyScheme, null);
    }

    private static void ApiKeyOrToken(WebApplication app) {
        Route(app, "/api/keys").RequireAuthorization(static policy => policy
            .AddAuthenticationSchemes(ApiKeyScheme, JwtBearerDefaults.AuthenticationScheme)
            .RequireAuthenticatedUser());
    }

    private static string Alternative(string scheme) {
        return $$"""{"{{scheme}}":[]}""";
    }

    // Each alternative of the operation's security, in its compact JSON form; an open operation has an empty list, which
    // differs from no list at all.
    private static IEnumerable<string> Security(JsonElement operation) {
        return operation.GetProperty("security").EnumerateArray()
            .Select(static requirement => JsonSerializer.Serialize(requirement, SecurityJsonContext.Default.JsonElement));
    }

    private static JsonElement Scheme(JsonElement document, string name) {
        return document.GetProperty("components").GetProperty("securitySchemes").GetProperty(name);
    }

    // The operation of a path: a POST on the operation wire, a GET on a route mapped by hand.
    private static JsonElement Operation(JsonElement document, string path) {
        var item = document.GetProperty("paths").GetProperty(path);
        return item.TryGetProperty("post", out var post) ? post : item.GetProperty("get");
    }

    private static IEndpointConventionBuilder Route(IEndpointRouteBuilder endpoints, string path) {
        return endpoints.MapGet(path, (RequestDelegate)(static _ => Task.CompletedTask))
            .WithMetadata(((Action)RouteShape).Method);
    }

    private static async Task<(JsonElement Document, IReadOnlyList<string> Warnings)> DocumentAsync(
        Action<WebApplicationBuilder> configure,
        Action<WebApplication>? map = null,
        bool operations = true,
        string? environment = null) {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions {
            EnvironmentName = environment ?? Environments.Production
        });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var warnings = new WarningLoggerProvider();
        builder.Logging.ClearProviders().AddProvider(warnings);
        builder.Services.ConfigureElarionJson(static o => o.TypeInfoResolvers.Add(SecurityJsonContext.Default));
        builder.Services.AddProblemDetails();
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton(new OperationDispatcher()
            .MapDelegate<ReadInvoices, Invoice>("invoices.read",
                static (_, _, _) => ValueTask.FromResult(Result<Invoice>.Success(new Invoice("1"))),
                OperationTransports.Rpc, errors: [],
                client: new OperationClientMetadata { RequiresAuthentication = true, Permissions = ["invoices.read"] })
            .MapDelegate<ReadInvoices, Invoice>("status.read",
                static (_, _, _) => ValueTask.FromResult(Result<Invoice>.Success(new Invoice("ok"))),
                OperationTransports.Rpc, errors: [], client: new OperationClientMetadata { AllowAnonymous = true })
            .MapDelegate<ReadInvoices, Invoice>("things.plain",
                static (_, _, _) => ValueTask.FromResult(Result<Invoice>.Success(new Invoice("plain"))),
                OperationTransports.Rpc, errors: [])
            .Freeze());
        builder.Services.AddElarionOperations();
        configure(builder);
        builder.Services.AddElarionOpenApi();

        await using var app = builder.Build();
        if (operations)
            app.MapElarionOperations();
        map?.Invoke(app);
        app.MapOpenApi().AllowAnonymous();
        await app.StartAsync(Ct);
        try {
            using var client = new HttpClient {
                BaseAddress = new Uri(app.Services.GetRequiredService<IServer>()
                    .Features.Get<IServerAddressesFeature>()!.Addresses.First())
            };
            var json = await client.GetStringAsync("/openapi/v1.json", Ct);
            using var document = JsonDocument.Parse(json);
            return (document.RootElement.Clone(), warnings.Messages);
        }
        finally {
            await app.StopAsync(Ct);
        }
    }

    private static void RouteShape() {
    }

    // An authentication handler the framework does not know; it is never asked to authenticate.
    private sealed class KeyHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder) {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() {
            return Task.FromResult(AuthenticateResult.NoResult());
        }
    }

    private sealed class WarningLoggerProvider : ILoggerProvider {
        private readonly List<string> _messages = [];

        public IReadOnlyList<string> Messages {
            get {
                lock (_messages) return [.. _messages];
            }
        }

        public ILogger CreateLogger(string categoryName) {
            return categoryName.StartsWith("Elarion.AspNetCore.OpenApi", StringComparison.Ordinal)
                ? new Logger(this)
                : Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        }

        public void Dispose() {
        }

        private sealed class Logger(WarningLoggerProvider owner) : ILogger {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull {
                return null;
            }

            public bool IsEnabled(LogLevel logLevel) {
                return logLevel >= LogLevel.Warning;
            }

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) {
                if (logLevel != LogLevel.Warning) return;
                lock (owner._messages) owner._messages.Add(formatter(state, exception));
            }
        }
    }
}
