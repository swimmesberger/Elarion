using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Tests.Authorization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Elarion.Tests.AspNetCore;

/// <summary>
/// Spec 0086 over HTTP, in an application the real generators compiled: a generated route serves an operation, a
/// stream mapped by the host through <c>ElarionHttpResults</c> refuses a stream handler that is no operation (FR-014),
/// and the HTTP transports a caller enters through check the request's user against the operation they reach also when
/// they are reached from the code of an admitted operation (FR-024): the generated route, the operation wire,
/// <c>ElarionHttpResults</c>, the Web Push endpoints and the session endpoint.
/// </summary>
/// <remarks>
/// "From the code of an admitted operation" is real: the operation <c>entry.relay</c> admits its caller, and its handler
/// sends a request to the same in-memory server, which carries the handler's execution context into the request
/// (<see cref="TestServerOptions.PreserveExecutionContext"/>), as an in-process call of an endpoint from the application's
/// code would.
/// </remarks>
public sealed class ATransportIsACallersEntryOverHttpTests {
    private const string HeaderScheme = "Header";
    private const string UserHeader = "X-User";
    private const string PermissionsHeader = "X-Permissions";

    private const string Source =
        """
        using System.Collections.Generic;
        using System.Net.Http;
        using System.Runtime.CompilerServices;
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Modules;
        using Elarion.Abstractions.Results;
        using Elarion.WebPush;
        using Microsoft.Extensions.Logging;

        namespace Sample.Entry {
            [AppModule("Entry")]
            public static partial class EntryModule;

            [Operation("entry.target")]
            [HttpEndpoint("target")]
            public sealed class Target(ILogger<Target> log) : IHandler<Target.Query, Result<Target.Answer>> {
                public sealed record Query : IQuery;
                public sealed record Answer(string Text);
                public ValueTask<Result<Answer>> HandleAsync(Query request, CancellationToken ct) {
                    log.LogInformation("ran");
                    return ValueTask.FromResult<Result<Answer>>(new Answer("target ran"));
                }
            }

            [Operation("entry.targetStream")]
            public sealed class TargetStream(ILogger<TargetStream> log) : IStreamHandler<TargetStream.Request, string> {
                public sealed record Request;
                public ValueTask<Result<IAsyncEnumerable<string>>> HandleAsync(Request request, CancellationToken ct) {
                    log.LogInformation("ran");
                    return ValueTask.FromResult(Result<IAsyncEnumerable<string>>.Success(Items(ct)));
                }
                private static async IAsyncEnumerable<string> Items([EnumeratorCancellation] CancellationToken ct) {
                    await Task.Yield();
                    yield return "streamed";
                }
            }

            public sealed class TailPages(ILogger<TailPages> log) : IStreamHandler<TailPages.Request, string> {
                public sealed record Request;
                public ValueTask<Result<IAsyncEnumerable<string>>> HandleAsync(Request request, CancellationToken ct) {
                    log.LogInformation("ran");
                    return ValueTask.FromResult(Result<IAsyncEnumerable<string>>.Success(Items(ct)));
                }
                private static async IAsyncEnumerable<string> Items([EnumeratorCancellation] CancellationToken ct) {
                    await Task.Yield();
                    yield return "page";
                }
            }

            [Operation("entry.relay")]
            [HttpEndpoint("relay")]
            public sealed class Relay(HttpClient client, ILogger<Relay> log) : IHandler<Relay.Command, Result<Relay.Answer>> {
                public sealed record Command(string Method, string Path, string? User, string? Permissions) : ICommand;
                public sealed record Answer(int Status, string Body);
                public async ValueTask<Result<Answer>> HandleAsync(Command request, CancellationToken ct) {
                    log.LogInformation("ran");
                    using var message = new HttpRequestMessage(new HttpMethod(request.Method), request.Path);
                    if (request.User is not null) message.Headers.Add("X-User", request.User);
                    if (request.Permissions is not null) message.Headers.Add("X-Permissions", request.Permissions);
                    if (request.Method == "POST")
                        message.Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
                    using var response = await client.SendAsync(message, ct);
                    return new Answer((int)response.StatusCode, await response.Content.ReadAsStringAsync(ct));
                }
            }

            public sealed class RecordDelivery(ILogger<RecordDelivery> log) : IHandler<RecordDelivery.Command, Result<string>> {
                public sealed record Command : ICommand;
                public ValueTask<Result<string>> HandleAsync(Command request, CancellationToken ct) {
                    log.LogInformation("ran");
                    return ValueTask.FromResult<Result<string>>("recorded");
                }
            }

            [Operation("entry.pushKey", Transports = OperationTransports.None)]
            public sealed class PushKey(ILogger<PushKey> log)
                : IHandler<WebPushPublicKeyRequest, Result<WebPushPublicKeyResponse>> {
                public ValueTask<Result<WebPushPublicKeyResponse>> HandleAsync(WebPushPublicKeyRequest request,
                    CancellationToken ct) {
                    log.LogInformation("ran");
                    return ValueTask.FromResult<Result<WebPushPublicKeyResponse>>(new WebPushPublicKeyResponse("key"));
                }
            }

            [Operation("entry.pushSubscribe", Transports = OperationTransports.None)]
            public sealed class PushSubscribe : IHandler<PushSubscriptionRequest, Result<Unit>> {
                public ValueTask<Result<Unit>> HandleAsync(PushSubscriptionRequest request, CancellationToken ct) =>
                    ValueTask.FromResult(Result<Unit>.Success(Unit.Value));
            }

            [Operation("entry.pushUnsubscribe", Transports = OperationTransports.None)]
            public sealed class PushUnsubscribe : IHandler<WebPushUnsubscribeRequest, Result<Unit>> {
                public ValueTask<Result<Unit>> HandleAsync(WebPushUnsubscribeRequest request, CancellationToken ct) =>
                    ValueTask.FromResult(Result<Unit>.Success(Unit.Value));
            }
        }
        """;

    private const string Pipeline =
        """
        app.UseElarion();
        app.MapGroup("/api").MapElarion();
        app.MapElarionWebPush();
        app.MapGet("/api/target-stream", (Microsoft.AspNetCore.Http.RequestDelegate)(context =>
            Elarion.AspNetCore.ElarionHttpResults.ToStreamResult<Sample.Entry.TargetStream.Request, string>(
                new Sample.Entry.TargetStream.Request()).ExecuteAsync(context)));
        app.MapGet("/api/tail-pages", (Microsoft.AspNetCore.Http.RequestDelegate)(context =>
            Elarion.AspNetCore.ElarionHttpResults.ToStreamResult<Sample.Entry.TailPages.Request, string>(
                new Sample.Entry.TailPages.Request()).ExecuteAsync(context)));
        app.MapGet("/by-hand/target", async (Elarion.Abstractions.IOperationSender sender, System.Threading.CancellationToken ct) =>
            Elarion.AspNetCore.ElarionHttpResults.ToResult(
                await sender.SendAsync<Sample.Entry.Target.Query, Sample.Entry.Target.Answer>(new Sample.Entry.Target.Query(), ct)));
        #pragma warning disable ELAUTH021 // the webhook verifies its caller's signature itself and acts for the application
        app.MapPost("/webhooks/delivery", async (Microsoft.AspNetCore.Http.HttpRequest request,
            Elarion.Abstractions.IHandlerSender sender, System.Threading.CancellationToken ct) => {
            if (request.Headers["X-Signature"] != "signed")
                return Microsoft.AspNetCore.Http.Results.Unauthorized();
            return Elarion.AspNetCore.ElarionHttpResults.ToResult(
                await sender.SendAsync<Sample.Entry.RecordDelivery.Command, string>(new Sample.Entry.RecordDelivery.Command(), ct));
        });
        #pragma warning restore ELAUTH021
        """;

    private static readonly Lazy<Func<Action<WebApplicationBuilder>, WebApplication>> Host =
        new(static () => CompiledWebApplication.Compile("TransportIsACallersEntryOverHttp", Source,
            """elarion.UseInMemory().UseMcp(mcp => mcp.Module("Entry"))""", pipeline: Pipeline));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string RelayOnly = "entry.relay";

    private const string MayCallAll = "entry.relay,entry.target,entry.targetStream,entry.pushKey";

    public static TheoryData<string, string, string, string> Transports => new() {
        { "the generated route", "GET", "/api/target", "Target" },
        { "the operation wire", "POST", "/api/rpc/entry.target", "Target" },
        { "a stream the host maps through ElarionHttpResults", "GET", "/api/target-stream", "TargetStream" },
        { "the Web Push public-key endpoint", "GET", "/webpush/public-key", "PushKey" }
    };

    [Theory]
    [MemberData(nameof(Transports))]
    public async Task Spec0086_FR021_AnHttpTransport_ServesACallerWithThePermission_AndForbidsOneWithout(
        string transport, string method, string path, string handler) {
        await using var host = await StartAsync();

        var refused = await host.SendAsync(method, path, "rita", RelayOnly);
        var served = await host.SendAsync(method, path, "ed", MayCallAll);

        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden, transport);
        served.StatusCode.Should().Be(HttpStatusCode.OK, transport);
        host.Ran(handler).Should().Be(1, $"{handler} ran for the caller {transport} admitted");
    }

    [Theory]
    [MemberData(nameof(Transports))]
    public async Task Spec0086_FR024_AnHttpTransport_ReachedInsideAnAdmittedOperation_ForbidsTheRequestsUserWithoutThePermission(
        string transport, string method, string path, string handler) {
        await using var host = await StartAsync();

        var relayed = await host.RelayAsync(method, path, "rita", RelayOnly);

        relayed.Status.Should().Be((int)HttpStatusCode.Forbidden, $"{transport} is a caller's entry");
        host.Ran("Relay").Should().Be(1, "the relay admitted its caller and ran");
        host.Ran(handler).Should().Be(0);
    }

    [Theory]
    [MemberData(nameof(Transports))]
    public async Task Spec0086_FR024_AnHttpTransport_ReachedInsideAnAdmittedOperation_ServesTheRequestsUserWithThePermission(
        string transport, string method, string path, string handler) {
        await using var host = await StartAsync();

        var relayed = await host.RelayAsync(method, path, "ed", MayCallAll);

        relayed.Status.Should().Be((int)HttpStatusCode.OK, transport);
        host.Ran(handler).Should().Be(1);
    }

    [Fact]
    public async Task Spec0086_FR024_TheSessionEndpoint_ReachedInsideAnAdmittedOperation_AnswersForTheRequestsUser() {
        await using var host = await StartAsync();

        var relayed = await host.RelayAsync("GET", "/api/session", "rita", RelayOnly);

        relayed.Status.Should().Be((int)HttpStatusCode.OK);
        var user = JsonNode.Parse(relayed.Body)!["user"]!;
        user["id"]!.GetValue<string>().Should().Be("rita");
        user["permissions"]!.AsArray().Select(static permission => permission!.GetValue<string>()).Should()
            .Equal("entry.relay");
    }

    [Fact]
    public async Task Spec0088_FR010_AStreamHandlerThatIsNoOperation_MappedByTheHost_HasNoWayIn() {
        await using var host = await StartAsync();

        var send = async () => await host.SendAsync("GET", "/api/tail-pages", "ed", MayCallAll);

        (await send.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should()
            .Contain("Elarion.Abstractions.IStreamOperation`2", "the host mapped a handler that has no way in");
        host.Ran("TailPages").Should().Be(0, "TailPages is no operation");
    }

    [Fact]
    public async Task Spec0088_ARouteWrittenByHandSaysWhetherItsCallerIsChecked_ARouteThatSendsThroughTheOperationSender_IsForbiddenToACallerWithoutThePermission() {
        await using var host = await StartAsync();

        var refused = await host.SendAsync("GET", "/by-hand/target", "rita", RelayOnly);
        var served = await host.SendAsync("GET", "/by-hand/target", "ed", MayCallAll);

        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden, "the route sends through the way in, which checks its caller");
        served.StatusCode.Should().Be(HttpStatusCode.OK);
        JsonNode.Parse(await served.Content.ReadAsStringAsync(Ct))!["text"]!.GetValue<string>().Should().Be("target ran");
        host.Ran("Target").Should().Be(1, "Target ran for the caller the way in admitted only");
    }

    // The webhook takes IHandlerSender and suppresses ELAUTH021 with its reason (HandlerInRequestCodeAnalyzerTests shows the
    // suppression); it checks the signature its caller sends, and a request without one is refused before anything runs.
    [Fact]
    public async Task Spec0088_ARouteWrittenByHandSaysWhetherItsCallerIsChecked_AWebhookThatVerifiesItsCaller_SendsAHandlerThatIsNoOperation() {
        await using var host = await StartAsync();

        var unsigned = await host.SendAsync(Webhook(signature: null));
        var signed = await host.SendAsync(Webhook(signature: "signed"));

        unsigned.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        signed.StatusCode.Should().Be(HttpStatusCode.OK, await signed.Content.ReadAsStringAsync(Ct));
        (await signed.Content.ReadAsStringAsync(Ct)).Should().Be("\"recorded\"");
        host.Ran("RecordDelivery").Should().Be(1, "the handler that is no operation ran for the signed request");
    }

    private static HttpRequestMessage Webhook(string? signature) {
        var request = new HttpRequestMessage(HttpMethod.Post, "/webhooks/delivery") {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        };
        if (signature is not null)
            request.Headers.Add("X-Signature", signature);
        return request;
    }

    private static async Task<TestApplication> StartAsync() {
        var logs = new OperationEntryHost.CapturedLogs();
        var app = Host.Value(builder => {
            builder.WebHost.UseTestServer(static options => options.PreserveExecutionContext = true);
            builder.Logging.AddProvider(logs);
            builder.Services.AddSingleton(static services =>
                ((TestServer)services.GetRequiredService<IServer>()).CreateClient());
            builder.Services.AddElarionWebPush(static options => options.Subject = "mailto:ops@example.com");
            builder.Services.AddAuthentication(HeaderScheme)
                .AddScheme<AuthenticationSchemeOptions, HeaderAuthenticationHandler>(HeaderScheme, null);
        });
        await app.StartAsync(Ct);
        return new TestApplication(app, logs);
    }

    private sealed class TestApplication(WebApplication app, OperationEntryHost.CapturedLogs logs) : IAsyncDisposable {
        private readonly HttpClient _client = app.GetTestClient();

        public OperationEntryHost.CapturedLogs Logs { get; } = logs;

        /// <summary>How often the module's handler <paramref name="handler"/> ran.</summary>
        public int Ran(string handler) {
            return Logs.Entries.Count(entry => entry.Category == "Sample.Entry." + handler && entry.Message == "ran");
        }

        public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request) {
            return _client.SendAsync(request, Ct);
        }

        public Task<HttpResponseMessage> SendAsync(string method, string path, string user, string permissions) {
            var request = new HttpRequestMessage(new HttpMethod(method), path);
            request.Headers.Add(UserHeader, user);
            request.Headers.Add(PermissionsHeader, permissions);
            if (method == "POST")
                request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
            return _client.SendAsync(request, Ct);
        }

        /// <summary>
        /// Calls <c>entry.relay</c> as <paramref name="user"/>, whose handler sends <paramref name="method"/>
        /// <paramref name="path"/> as the same user, and returns what that request was answered.
        /// </summary>
        public async Task<(int Status, string Body)> RelayAsync(string method, string path, string user,
            string permissions) {
            var request = new HttpRequestMessage(HttpMethod.Post, "/api/relay") {
                Content = new StringContent(new JsonObject {
                    ["method"] = method, ["path"] = path, ["user"] = user, ["permissions"] = permissions
                }.ToJsonString(), Encoding.UTF8, "application/json")
            };
            request.Headers.Add(UserHeader, user);
            request.Headers.Add(PermissionsHeader, permissions);
            using var response = await _client.SendAsync(request, Ct);
            var body = await response.Content.ReadAsStringAsync(Ct);
            response.StatusCode.Should().Be(HttpStatusCode.OK, $"the relay admits {user}: {body}");
            var answer = JsonNode.Parse(body)!;
            return (answer["status"]!.GetValue<int>(), answer["body"]!.GetValue<string>());
        }

        public async ValueTask DisposeAsync() {
            _client.Dispose();
            await app.StopAsync(Ct);
            await app.DisposeAsync();
        }
    }

    /// <summary>Signs in the user the request names, holding the permissions it names.</summary>
    private sealed class HeaderAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder) {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() {
            if (!Request.Headers.TryGetValue(UserHeader, out var user))
                return Task.FromResult(AuthenticateResult.NoResult());
            var permissions = Request.Headers[PermissionsHeader].ToString()
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var principal = OperationEntryHost.User(user.ToString(), permissions);
            return Task.FromResult(AuthenticateResult.Success(
                new AuthenticationTicket(new ClaimsPrincipal(principal.Identities.Single()), HeaderScheme)));
        }
    }
}
