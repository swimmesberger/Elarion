using Elarion.Tests.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Elarion.Identity;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Identity;
using Elarion.AspNetCore;
using Elarion.AspNetCore.Identity;
using Elarion.JsonRpc.Mcp;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Elarion.Tests.AspNetCore;

/// <summary>
/// Regression for the feedback bug: a handler injecting <c>ICurrentUser</c> must see the authenticated
/// principal under <b>every</b> transport — plain HTTP endpoints, the operation wire, and MCP —
/// although MCP runs each call in a DI scope of its own. No <c>IHttpContextAccessor</c>,
/// no <c>AsyncLocal</c>: the operation wire and HTTP read the request-scope snapshot; MCP seeds from the per-message
/// principal.
/// </summary>
public sealed class CurrentUserTransportTests {
    [Fact]
    public async Task HttpEndpoint_HandlerInRequestScope_ReadsCurrentUser() {
        await using var provider = BuildProvider();
        using var requestScope = provider.CreateScope();
        var context = CreateContext(requestScope.ServiceProvider, "", "user-http");
        await SeedRequestScopeAsync(context);

        // A minimal-API [HttpEndpoint] resolves its handler from the request scope (no child scope) — exactly
        // how the generated lambda binds [FromServices] — so it reads the middleware-built snapshot directly.
        var handler = requestScope.ServiceProvider.GetRequiredService<IHandler<WhoAmIQuery, Result<WhoAmIResponse>>>();
        var result = await handler.HandleAsync(new WhoAmIQuery(), TestContext.Current.CancellationToken);

        result.IsSuccess.Should().BeTrue();
        result.Value.UserId.Should().Be("user-http");
        result.Value.Authenticated.Should().BeTrue();
    }

    [Fact]
    public async Task ALateAuthenticatingEndpoint_SeedsItsOwnPrincipal_OverTheOneTheMiddlewareSaw() {
        await using var provider = BuildProvider();
        using var requestScope = provider.CreateScope();
        var context = CreateContext(requestScope.ServiceProvider, "", "browser-user");
        await SeedRequestScopeAsync(context);

        // The group's own scheme authenticates in the authorization middleware, after UseElarionCurrentUser ran.
        context.User = Authenticated("app-password-user");
        context.SeedElarionCurrentUser();

        requestScope.ServiceProvider.GetRequiredService<ICurrentUser>().UserId.Should().Be("app-password-user");
    }

    [Fact]
    public async Task Operation_HandlerReadsAuthenticatedCurrentUser() {
        await using var provider = BuildProvider();
        using var requestScope = provider.CreateScope();
        var context = CreateContext(requestScope.ServiceProvider, "{}", "user-42");
        await SeedRequestScopeAsync(context);

        // The operation runs in the request scope, where UseElarion seeded the current user.
        await new OperationEndpoint(Route(provider), SerializerOptions).InvokeAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        var result = ReadResponse(context).RootElement;
        result.GetProperty("userId").GetString().Should().Be("user-42");
        result.GetProperty("authenticated").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Mcp_ToolCall_HandlerReadsAuthenticatedCurrentUser() {
        await using var provider = BuildProvider();
                // MCP has no request scope; ElarionMcpServerTool captures RequestContext.User into the context, and the
        // current-user initializer seeds ICurrentUser from that captured principal — the snapshot the request scope gets from the middleware elsewhere.
        var context = new DispatchScopeContext();
        context.Set<ClaimsPrincipal>(Authenticated("user-mcp"));

        var result = await RpcToolInvoker.InvokeAsync(
            provider.GetRequiredService<OperationDispatcher>(), OperationTransports.Mcp, "whoami",
            JsonSerializer.SerializeToElement(new { }, SerializerOptions), provider, SerializerOptions, context,
            TestContext.Current.CancellationToken);

        result.IsError.Should().BeFalse();
        using var doc = JsonDocument.Parse(result.Text);
        doc.RootElement.GetProperty("userId").GetString().Should().Be("user-mcp");
        doc.RootElement.GetProperty("authenticated").GetBoolean().Should().BeTrue();
    }

    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web) {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver()
    };

    private static ServiceProvider BuildProvider() {
        var dispatcher = new OperationDispatcher()
            .Map<WhoAmIQuery, WhoAmIResponse>("whoami")
            .Freeze();

        var services = new ServiceCollection();
        services.AddLogging(builder => builder.ClearProviders());
        services.AddSingleton(dispatcher);
        services.AddElarionClaimsCurrentUser();
        services.AddScoped<IHandler<WhoAmIQuery, Result<WhoAmIResponse>>, WhoAmIHandler>();
        services.AddWayIn<WhoAmIQuery, Result<WhoAmIResponse>>();
        return services.BuildServiceProvider();
    }

    private static OperationRoute Route(IServiceProvider provider) {
        provider.GetRequiredService<OperationDispatcher>().TryGetRoute("whoami", OperationTransports.Rpc, out var route)
            .Should().BeTrue();
        return route;
    }

    private static ClaimsPrincipal Authenticated(string userId) {
        return new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", userId)], "test"));
    }

    private static DefaultHttpContext CreateContext(IServiceProvider requestScope, string body, string userId) {
        var context = new DefaultHttpContext {
            RequestServices = requestScope,
            User = Authenticated(userId)
        };
        context.Request.ContentType = "application/json";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        context.Response.Body = new MemoryStream();
        return context;
    }

    // Simulates app.UseElarion(): the middleware seeds the current-user snapshot into the request
    // scope (context.RequestServices), where the HTTP handler resolves it.
    private static Task SeedRequestScopeAsync(HttpContext context) {
        return new CurrentUserMiddleware(_ => Task.CompletedTask).InvokeAsync(context);
    }

    private static JsonDocument ReadResponse(HttpContext context) {
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body, Encoding.UTF8);
        return JsonDocument.Parse(reader.ReadToEnd());
    }

    private sealed record WhoAmIQuery;

    private sealed record WhoAmIResponse(string UserId, bool Authenticated);

    private sealed class WhoAmIHandler(ICurrentUser user) : IHandler<WhoAmIQuery, Result<WhoAmIResponse>> {
        public ValueTask<Result<WhoAmIResponse>> HandleAsync(WhoAmIQuery request, CancellationToken ct) {
            return ValueTask.FromResult<Result<WhoAmIResponse>>(new WhoAmIResponse(user.UserId, user.IsAuthenticated));
        }
    }
}
