using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Connections;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Serialization;
using Elarion.AspNetCore;
using Elarion.Connections.Simulation;
using Elarion.Diagnostics;
using Elarion.JsonRpc;
using Elarion.JsonRpc.Mcp;
using Elarion.Schema;
using Elarion.Tests.AspNetCore;
using Elarion.Tests.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Elarion.Tests.RateLimiting;

/// <summary>
/// The rate limit of an operation on every way in (spec 0137, ADR-0286), from a module assembly without a reference to a
/// web framework's limiter to a running host with every transport.
/// </summary>
public sealed class OperationRateLimitTests {
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const int Limit = 3;

    private const string Source =
        """
        using System.Collections.Generic;
        using System.Threading;
        using System.Threading.Tasks;
        using Elarion.Abstractions;
        using Elarion.Abstractions.Authorization;
        using Elarion.Abstractions.Modules;

        namespace Sample.Doors {
            [AppModule("Doors")]
            public static partial class DoorsModule;

            public sealed record Answer(string Text);

            [Operation]
            [AllowAnonymous, RateLimit("knock")]
            [HttpEndpoint(HttpVerb.Post, "knock")]
            public sealed class Knock : IHandler<Knock.Command, Result<Answer>> {
                public sealed record Command(string Name) : ICommand<Command, Answer>;

                public ValueTask<Result<Answer>> HandleAsync(Command request, CancellationToken ct) =>
                    new(new Answer("hello " + request.Name));
            }

            // Another operation with the same policy.
            [Operation]
            [AllowAnonymous, RateLimit("knock")]
            public sealed class Ring : IHandler<Ring.Command, Result<Answer>> {
                public sealed record Command(string Name) : ICommand;

                public ValueTask<Result<Answer>> HandleAsync(Command request, CancellationToken ct) =>
                    new(new Answer("ring " + request.Name));
            }

            [Operation]
            [RateLimit("enter")]
            public sealed class Enter : IHandler<Enter.Command, Result<Answer>> {
                public sealed record Command(string Name) : ICommand;

                public ValueTask<Result<Answer>> HandleAsync(Command request, CancellationToken ct) => new(new Answer("in"));
            }

            [Operation]
            [AllowAnonymous]
            public sealed class Look : IHandler<Look.Query, Result<Answer>> {
                public sealed record Query(string Name) : IQuery;

                public ValueTask<Result<Answer>> HandleAsync(Query request, CancellationToken ct) => new(new Answer("seen"));
            }

            // Calls the other operation as the application does, or as its caller.
            [Operation]
            [AllowAnonymous]
            public sealed class Relay(IHandlerSender handlers, IOperationSender operations)
                : IHandler<Relay.Command, Result<Answer>> {
                public sealed record Command(int Times, bool AsCaller) : ICommand;

                public async ValueTask<Result<Answer>> HandleAsync(Command request, CancellationToken ct) {
                    var admitted = 0;
                    for (var i = 0; i < request.Times; i++) {
                        var command = new Knock.Command("relay");
                        var result = request.AsCaller
                            ? await operations.SendAsync(command, ct)
                            : await handlers.SendAsync(command, ct);
                        if (result.IsSuccess) admitted++;
                    }

                    return new Answer(admitted.ToString());
                }
            }

            [Operation]
            [AllowAnonymous, RateLimit("watch")]
            public sealed class Watch : IStreamHandler<Watch.Query, int> {
                public sealed record Query(int Count) : IQuery;

                public ValueTask<Result<IAsyncEnumerable<int>>> HandleAsync(Query request, CancellationToken ct) =>
                    new(Result<IAsyncEnumerable<int>>.Success(CountAsync(request.Count)));

                private static async IAsyncEnumerable<int> CountAsync(int count) {
                    for (var i = 0; i < count; i++) {
                        await Task.Yield();
                        yield return i;
                    }
                }
            }
        }
        """;

    private const string Pipeline =
        """
        app.UseElarion();
        var api = app.MapGroup("/api");
        api.MapElarion();
        api.MapGet("/watch", static (int count) =>
            Elarion.AspNetCore.ElarionHttpResults.ToStreamResult<Sample.Doors.Watch.Query, int>(new(count)));
        """;

    private static readonly Lazy<Func<Action<WebApplicationBuilder>, WebApplication>> Host =
        new(static () => CompiledWebApplication.Compile("RateLimits", Source,
            """elarion.UseInMemory().UseMcp(mcp => mcp.Module("Doors"))""",
            """[assembly: Elarion.Abstractions.Modules.SwitchableModules("Doors")]""", Pipeline));

    private static WebApplication Build(Action<IServiceCollection> configure) {
        return Host.Value(builder => {
            builder.WebHost.UseKestrelCore().UseUrls("http://127.0.0.1:0");
            configure(builder.Services);
        });
    }

    private static async Task<Doors> StartAsync() {
        var app = Build(static services => {
            foreach (var policy in new[] { "knock", "enter", "watch" })
                services.AddElarionRateLimit(policy, Limit, TimeSpan.FromHours(1));
        });
        await app.StartAsync(Ct);
        return new Doors(app);
    }

    /// <summary>Every way in to the operation; the last one is a transport that knows nothing of a rate limit.</summary>
    public enum WayIn { OperationWire, HttpEndpoint, JsonRpc, Connection, ConnectionWithOneScope, Mcp, Agent, OwnTransport }

    public static TheoryData<WayIn> WaysIn => new(Enum.GetValues<WayIn>());

    // FR-008, FR-013, FR-014: a call counts once on each way in, and what one used up is used up on all of them.
    [Theory]
    [MemberData(nameof(WaysIn))]
    public async Task Spec0137_FR008_FR014_EveryWayIn_CountsACallOnce_IntoOneCount(WayIn wayIn) {
        await using var doors = await StartAsync();

        for (var i = 0; i < Limit; i++) (await doors.CallAsync(wayIn, "doors.knock")).Should().BeNull($"call {i + 1}");

        foreach (var other in Enum.GetValues<WayIn>())
            (await doors.CallAsync(other, "doors.knock")).Should().Be(ErrorCodes.RateLimited, $"over the limit on {other}");
        foreach (var other in Enum.GetValues<WayIn>().Except([WayIn.HttpEndpoint])) {
            (await doors.CallAsync(other, "doors.ring")).Should().Be(ErrorCodes.RateLimited, $"the policy of doors.ring, {other}");
            (await doors.CallAsync(other, "doors.look")).Should().BeNull($"doors.look has no policy, {other}");
        }
    }

    [Theory]
    [InlineData(WayIn.OperationWire)]
    [InlineData(WayIn.HttpEndpoint)]
    [InlineData(WayIn.JsonRpc)]
    [InlineData(WayIn.Mcp)]
    [InlineData(WayIn.Agent)]
    public async Task Spec0137_FR012_TheLimit_ComesBeforeTheArguments(WayIn wayIn) {
        await using var doors = await StartAsync();

        for (var i = 0; i < Limit; i++)
            (await doors.CallAsync(wayIn, "doors.knock", """{"name":7}""")).Should().NotBeNull().And.NotBe(ErrorCodes.RateLimited);

        (await doors.CallAsync(wayIn, "doors.knock", """{"name":7}""")).Should().Be(ErrorCodes.RateLimited);
    }

    // FR-015: an anonymous caller is refused by the operation's permission, and those calls count.
    [Theory]
    [MemberData(nameof(WaysIn))]
    public async Task Spec0137_FR015_ACallThatAuthorizationRefuses_Counts(WayIn wayIn) {
        if (wayIn == WayIn.HttpEndpoint) return;
        await using var doors = await StartAsync();

        for (var i = 0; i < Limit; i++) (await doors.CallAsync(wayIn, "doors.enter")).Should().Be(ErrorCodes.Unauthorized);

        (await doors.CallAsync(wayIn, "doors.enter")).Should().Be(ErrorCodes.RateLimited);
    }

    [Fact]
    public async Task Spec0137_FR016_ACallOfTheApplication_DoesNotCount_AndOneForACallerDoes() {
        await using var doors = await StartAsync();

        (await doors.RelayAsync(10, false)).Should().Be("10");
        (await doors.RelayAsync(10, true)).Should().Be(Limit.ToString());
        (await doors.CallAsync(WayIn.OperationWire, "doors.knock")).Should().Be(ErrorCodes.RateLimited);
    }

    [Fact]
    public async Task Spec0137_FR004_TheStartOfAStream_IsOneCall() {
        await using var doors = await StartAsync();

        for (var i = 0; i < Limit; i++) {
            var answer = await doors.Client.GetAsync("/api/watch?count=20", Ct);
            answer.StatusCode.Should().Be(HttpStatusCode.OK);
            (await answer.Content.ReadAsStringAsync(Ct)).Should().Contain("data: 19");
        }

        (await doors.Client.GetAsync("/api/watch?count=20", Ct)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task Spec0137_FR019_OverHttp_TheAnswerSaysWhenToTryAgain() {
        await using var doors = await StartAsync();
        for (var i = 0; i < Limit; i++) await doors.CallAsync(WayIn.OperationWire, "doors.knock");

        foreach (var path in new[] { "/api/rpc/doors.knock", "/api/knock" }) {
            var answer = await doors.Client.PostAsync(path, Doors.Json("""{"name":"ada"}"""), Ct);

            answer.StatusCode.Should().Be(HttpStatusCode.TooManyRequests, path);
            answer.Headers.RetryAfter!.Delta!.Value.TotalSeconds.Should().BeInRange(3_000, 3_600);
            var problem = JsonNode.Parse(await answer.Content.ReadAsStringAsync(Ct))!;
            problem["data"]!["retryAfterSeconds"]!.GetValue<int>().Should().BeInRange(3_000, 3_600);
        }
    }

    [Fact]
    public async Task Spec0137_FR019_AToolsText_SaysWhenToTryAgain() {
        await using var doors = await StartAsync();
        for (var i = 0; i < Limit; i++) await doors.CallAsync(WayIn.Mcp, "doors.knock");

        var result = await doors.ToolAsync(OperationTransports.Mcp, "doors.knock", """{"name":"ada"}""");

        result.Text.Should().MatchRegex("^Too many calls. Try again in [0-9]+ seconds.$");
        result.ErrorCode.Should().Be(-32007);
    }

    [Fact]
    public async Task Spec0137_FR020_FR021_TheError_IsInTheContract_OfExactlyTheOperationsWithAPolicy() {
        await using var doors = await StartAsync();

        var schema = JsonNode.Parse(OperationSchemaExporter.Generate(doors.Services, new OperationSchemaExportOptions {
            HttpEndpoints = HttpEndpointContracts.Read(doors.App)
        }))!;

        schema["methods"]!["doors.knock"]!["errors"]!["rate_limited"]!["data"]!["properties"]!["retryAfterSeconds"]
            .Should().NotBeNull();
        schema["methods"]!["doors.look"]!["errors"]?["rate_limited"].Should().BeNull();
        doors.Services.GetRequiredService<OperationDispatcher>().AllRoutes
            .Where(static route => route.Name.StartsWith("doors.", StringComparison.Ordinal)).ToDictionary(static route => route.Name, static route => route.RateLimit).Should().BeEquivalentTo(
                new Dictionary<string, string?> {
                    ["doors.knock"] = "knock", ["doors.ring"] = "knock", ["doors.enter"] = "enter", ["doors.look"] = null,
                    ["doors.relay"] = null
                });
        var endpoints = ((IEndpointRouteBuilder)doors.App).DataSources.SelectMany(static source => source.Endpoints)
            .OfType<RouteEndpoint>().Where(static e => e.RoutePattern.RawText is "/api/knock" or "/api/rpc/doors.look");
        foreach (var endpoint in endpoints)
            endpoint.Metadata.GetOrderedMetadata<IProducesResponseTypeMetadata>().Any(static p => p.StatusCode == 429)
                .Should().Be(endpoint.RoutePattern.RawText == "/api/knock");
    }

    [Fact]
    public async Task Spec0137_FR022_CallsAreCountedInTheMetrics_ByPolicyAndOperation() {
        using var meters = new MeterCollector(HandlerTelemetry.MeterName);
        await using var doors = await StartAsync();

        for (var i = 0; i <= Limit; i++) await doors.CallAsync(WayIn.OperationWire, "doors.enter");

        var calls = meters.Measurements.Where(static m => m.InstrumentName == "elarion.rate_limit.calls"
                                                          && m.Tags["elarion.operation"] as string == "doors.enter").ToArray();
        calls.Should().Contain(static m => m.Tags["elarion.rate_limit.outcome"] as string == "admitted")
            .And.Contain(static m => m.Tags["elarion.rate_limit.outcome"] as string == "refused")
            .And.OnlyContain(static m => m.Tags["elarion.rate_limit.policy"] as string == "enter" && m.Tags.Count == 3);
    }

    [Fact]
    public async Task Spec0137_FR010_AHostWithoutThePolicy_DoesNotStart_AndSaysWhatToAdd() {
        await using var app = Build(static services => services
            .AddElarionRateLimit("knock", 1, TimeSpan.FromHours(1)).AddElarionRateLimit("enter", 1, TimeSpan.FromHours(1)));

        var act = () => app.StartAsync(Ct);

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("*Watch of module Doors*'watch'*AddElarionRateLimit(\"watch\"*").Which.Message.Should().NotContain("'knock'");
    }

    [Fact]
    public async Task Spec0137_FR010_AModuleThatIsSwitchedOff_NeedsNoPolicy() {
        await using var app = Host.Value(static builder => {
            builder.WebHost.UseKestrelCore().UseUrls("http://127.0.0.1:0");
            builder.Configuration["Modules:Doors:Enabled"] = "false";
        });

        await app.StartAsync(Ct);

        app.Services.GetRequiredService<OperationDispatcher>().AllRoutes
            .Should().NotContain(static route => route.Name.StartsWith("doors.", StringComparison.Ordinal));
    }

    /// <summary>The running host, called on each way in as the same anonymous caller at 127.0.0.1.</summary>
    private sealed class Doors : IAsyncDisposable {
        private readonly ConnectionOperationInvoker _perMessage;
        private readonly ConnectionOperationInvoker _oneScope;
        private readonly OperationDispatcher _dispatcher;
        private readonly JsonSerializerOptions _json;

        public Doors(WebApplication app) {
            App = app;
            Client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
            _dispatcher = app.Services.GetRequiredService<OperationDispatcher>();
            _json = app.Services.GetRequiredService<IElarionJsonSerialization>().Options;
            var connection = new SimulatedClientConnection(
                principal: new ClaimsPrincipal(new ClaimsIdentity()), remoteAddress: IPAddress.Loopback);
            _perMessage = new ConnectionOperationInvoker(app.Services, connection);
            _oneScope = new ConnectionOperationInvoker(app.Services, connection,
                new ConnectionOperationInvokerOptions { ScopeMode = ConnectionDispatchScopeMode.PerConnection });
        }

        public WebApplication App { get; }

        public IServiceProvider Services => App.Services;

        public HttpClient Client { get; }

        /// <summary>The code of the refusal, or null for an answer.</summary>
        public async Task<string?> CallAsync(WayIn wayIn, string operation, string arguments = """{"name":"ada"}""") {
            switch (wayIn) {
                case WayIn.OperationWire:
                    return await PostAsync("/api/rpc/" + operation, arguments);
                case WayIn.HttpEndpoint:
                    return await PostAsync("/api/knock", arguments);
                case WayIn.JsonRpc: {
                    await using var scope = Scope();
                    using var parameters = JsonDocument.Parse(arguments);
                    var response = await new JsonRpcDispatcher(_dispatcher, _json, transport: OperationTransports.Connection)
                        .DispatchAsync(new JsonRpcRequest { Jsonrpc = "2.0", Method = operation, Params = parameters.RootElement },
                            scope.ServiceProvider, Ct);
                    return response.Error?.Data?.Code;
                }
                case WayIn.Connection:
                case WayIn.ConnectionWithOneScope:
                    return Code(await (wayIn == WayIn.Connection ? _perMessage : _oneScope)
                        .InvokeNamedAsync(_dispatcher, operation, Request(operation, arguments), Ct));
                case WayIn.Mcp:
                    return (await ToolAsync(OperationTransports.Mcp, operation, arguments)).ErrorData?.Code;
                case WayIn.Agent:
                    return (await ToolAsync(OperationTransports.Agent, operation, arguments, "agent")).ErrorData?.Code;
                case WayIn.OwnTransport: {
                    await using var scope = Scope();
                    return Code(await _dispatcher.DispatchAsync(
                        operation, Request(operation, arguments), scope.ServiceProvider, Ct));
                }
                default:
                    throw new ArgumentOutOfRangeException(nameof(wayIn));
            }
        }

        public async Task<RpcToolResult> ToolAsync(
            OperationTransports transport, string operation, string arguments, string system = "mcp") {
            using var parameters = JsonDocument.Parse(arguments);
            return await RpcToolInvoker.InvokeAsync(_dispatcher, transport, operation, parameters.RootElement, Services, _json,
                new RpcToolCallOptions { Context = Context(), TelemetrySystem = system }, Ct);
        }

        public async Task<string> RelayAsync(int times, bool asCaller) {
            var answer = await Client.PostAsync("/api/rpc/doors.relay",
                Json($$"""{"times":{{times}},"asCaller":{{(asCaller ? "true" : "false")}}}"""), Ct);
            return JsonNode.Parse(await answer.Content.ReadAsStringAsync(Ct))!["text"]!.GetValue<string>();
        }

        public static StringContent Json(string body) {
            return new StringContent(body, Encoding.UTF8, "application/json");
        }

        private async Task<string?> PostAsync(string path, string body) {
            using var answer = await Client.PostAsync(path, Json(body), Ct);
            return answer.IsSuccessStatusCode
                ? null
                : JsonNode.Parse(await answer.Content.ReadAsStringAsync(Ct))!["code"]!.GetValue<string>();
        }

        private object Request(string operation, string arguments) {
            _dispatcher.TryGetRoute(operation, out var route).Should().BeTrue();
            return JsonSerializer.Deserialize(arguments, _json.GetTypeInfo(route.RequestType))!;
        }

        private static string? Code(Result<object> result) {
            return result.IsSuccess ? null : result.Error.Code;
        }

        private static DispatchScopeContext Context() {
            var context = new DispatchScopeContext();
            context.Set(new ClaimsPrincipal(new ClaimsIdentity()));
            context.Set(new CallerAddress(IPAddress.Loopback));
            return context;
        }

        private AsyncServiceScope Scope() {
            var scope = Services.CreateAsyncScope();
            scope.ServiceProvider.SeedScope(Context());
            return scope;
        }

        public async ValueTask DisposeAsync() {
            Client.Dispose();
            await _oneScope.DisposeAsync();
            await _perMessage.DisposeAsync();
            await App.StopAsync(Ct);
            await App.DisposeAsync();
        }
    }
}
