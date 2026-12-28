using System.Net;
using System.Text;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.ClientEvents;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Identity;
using Elarion.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;
using ResultUnit = Elarion.Abstractions.Results.Unit;

namespace Elarion.Tests.AspNetCore;

/// <summary>
/// The header <c>Elarion-Build</c> (spec 0162, "An old page learns that it is old"): in every answer of the operation wire and of
/// the client events, the same on every node of one build.
/// </summary>
public sealed class BuildHeaderTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // FR-008, and "a call the server refuses names the build as well": the refusal of a handler, and of the wire itself.
    [Theory]
    [InlineData("POST", "/rpc/things.find", "application/json", HttpStatusCode.OK)]
    [InlineData("POST", "/rpc/things.touch", "application/json", HttpStatusCode.NoContent)]
    [InlineData("POST", "/rpc/things.forbidden", "application/json", HttpStatusCode.Forbidden)]
    [InlineData("POST", "/rpc/things.unknown", "application/json", HttpStatusCode.NotFound)]
    [InlineData("QUERY", "/rpc/things.touch", "application/json", HttpStatusCode.MethodNotAllowed)]
    [InlineData("POST", "/rpc/things.find", "text/plain", HttpStatusCode.UnsupportedMediaType)]
    public async Task Spec0162_AnAnswerOfTheOperationWire_NamesTheBuild(
        string method, string url, string contentType, HttpStatusCode status) {
        await using var host = await StartAsync();

        using var response = await SendAsync(host, method, url, contentType);

        response.StatusCode.Should().Be(status);
        BuildOf(response).Should().Be("build-1");
    }

    // FR-008: the host answers the failure itself, and its exception handler clears the headers of the answer it replaces.
    [Fact]
    public async Task Spec0162_AFailureLeftToTheHost_NamesTheBuild() {
        await using var host = await StartAsync(leaveToHost: true);

        using var response = await SendAsync(host, "POST", "/rpc/things.break");

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        BuildOf(response).Should().Be("build-1");
    }

    // FR-008: the host's own condition refuses before the endpoint runs.
    [Theory]
    [InlineData("/rpc/things.find")]
    [InlineData("/events")]
    public async Task Spec0162_ARefusalOfTheHostsAuthorization_NamesTheBuild(string url) {
        await using var host = await StartAsync(requireAuthorization: true);

        using var response = await SendAsync(host, url == "/events" ? "GET" : "POST", url);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        BuildOf(response).Should().Be("build-1");
    }

    // "Given a page that makes no calls and listens to events, when its stream connects to the new server": the header is
    // there with the first byte, so the page need not wait for an event.
    [Theory]
    [InlineData("""[{"topic":"test.thingChanged"}]""", HttpStatusCode.OK)]
    [InlineData("""[{"topic":"test.unknown"}]""", HttpStatusCode.NotFound)]
    public async Task Spec0162_TheStreamOfClientEvents_NamesTheBuild(string subscriptions, HttpStatusCode status) {
        await using var host = await StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(host.Urls.First()) };

        using var response = await client.GetAsync("/events?subscriptions=" + Uri.EscapeDataString(subscriptions),
            HttpCompletionOption.ResponseHeadersRead, Ct);

        response.StatusCode.Should().Be(status);
        BuildOf(response).Should().Be("build-1");
    }

    // FR-009: nobody registers the identity here, so it is that of the composed code, on both nodes and on both endpoints.
    [Fact]
    public async Task Spec0162_TwoNodesOfOneBuild_NameTheSame_AndNothingAboutIt() {
        await using var first = await StartAsync(build: null);
        await using var second = await StartAsync(build: null);

        using var one = await SendAsync(first, "POST", "/rpc/things.find");
        using var two = await SendAsync(second, "POST", "/rpc/things.find");
        using var events = await SendAsync(second, "GET", "/events");

        BuildOf(one).Should().MatchRegex("^[0-9a-f]{32}$");
        BuildOf(two).Should().Be(BuildOf(one));
        BuildOf(events).Should().Be(BuildOf(one));
    }

    // The routes beside the wire are no generated client's, and a page of another application may call them.
    [Fact]
    public async Task ARouteOfTheApplication_NamesNoBuild() {
        await using var host = await StartAsync();

        using var response = await SendAsync(host, "GET", "/status");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.Contains(BuildIdentity.HttpHeader).Should().BeFalse();
    }

    private static string BuildOf(HttpResponseMessage response) {
        return response.Headers.GetValues(BuildIdentity.HttpHeader).Should().ContainSingle().Subject;
    }

    private static async Task<HttpResponseMessage> SendAsync(
        WebApplication host, string method, string url, string contentType = "application/json") {
        using var client = new HttpClient { BaseAddress = new Uri(host.Urls.First()) };
        using var request = new HttpRequestMessage(new HttpMethod(method), url);
        if (method != "GET") request.Content = new StringContent("{}", Encoding.UTF8, contentType);
        return await client.SendAsync(request, Ct);
    }

    private static async Task<WebApplication> StartAsync(
        string? build = "build-1", bool requireAuthorization = false, bool leaveToHost = false) {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.ConfigureElarionJson(static o => o.EnableReflectionFallback = true);
        if (build is not null) builder.Services.AddSingleton(new BuildIdentity(build));
        builder.Services.AddSingleton(new OperationDispatcher()
            .MapDelegate<ThingQuery, Thing>("things.find",
                static (_, _, _) => ValueTask.FromResult(Result<Thing>.Success(new Thing("ada"))), OperationTransports.Rpc)
            .MapDelegate<ThingCommand, ResultUnit>("things.touch",
                static (_, _, _) => ValueTask.FromResult(Result<ResultUnit>.Success(default)), OperationTransports.Rpc)
            .MapDelegate<ThingCommand, Thing>("things.forbidden",
                static (_, _, _) => ValueTask.FromResult<Result<Thing>>(AppError.Forbidden("Not you.")), OperationTransports.Rpc)
            .MapDelegate<ThingCommand, Thing>("things.break",
                static (_, _, _) => throw new InvalidOperationException("broken"), OperationTransports.Rpc)
            .Freeze());
        builder.Services.AddElarionOperations();
        builder.Services.AddElarionClientEvents(static events => events.AddTopic<ThingChanged>("test.thingChanged"));
        builder.Services.AddScoped<ICurrentUser>(static _ => new SignedIn());
        builder.Services.AddAuthentication().AddBearerToken();
        builder.Services.AddAuthorization();

        if (leaveToHost) builder.Services.ConfigureElarionUnexpectedErrors(static o => o.LeaveToHost = static _ => true);

        var app = builder.Build();
        if (leaveToHost)
            app.UseExceptionHandler(static handler => handler.Run(static context => {
                context.Response.StatusCode = StatusCodes.Status409Conflict;
                return Task.CompletedTask;
            }));
        app.UseAuthentication();
        app.UseElarion();
        app.UseAuthorization();
        var operations = app.MapElarionOperations();
        var stream = app.MapElarionClientEvents();
        app.MapGet("/status", static () => "fine");
        if (requireAuthorization) {
            operations.RequireAuthorization();
            stream.RequireAuthorization();
        }

        await app.StartAsync(Ct);
        return app;
    }

    private sealed record ThingQuery : IQuery;

    private sealed record ThingCommand : ICommand;

    private sealed record Thing(string Name);

    private sealed record ThingChanged(int Id) : IClientEvent;

    private sealed class SignedIn : ICurrentUser {
        public string UserId => "ada";
        public string? Email => null;
        public IReadOnlyList<string> Roles => [];
        public bool IsAuthenticated => true;

        public bool IsInRole(string role) {
            return false;
        }
    }
}
