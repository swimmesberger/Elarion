using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Serialization;
using Elarion.AspNetCore;
using Elarion.AspNetCore.Mcp;
using Elarion.Diagnostics;
using Elarion.JsonRpc;
using Elarion.JsonRpc.Mcp;
using Elarion.Schema;
using Elarion.Tests.Authorization;
using Elarion.Tests.Operations;
using Elarion.Tests.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace Elarion.Tests.AspNetCore;

/// <summary>
/// Spec 0161, scenario "An operation is renamed" (FR-021 to FR-025): the operation <c>entry.target</c>, whose pipeline and
/// way in the generators wrote, kept the former name <c>entry.goal</c>, and a caller of the last release still uses it on
/// each transport that routes by name.
/// </summary>
public sealed class FormerOperationNameTests {
    private const string Present = "entry.target";
    private const string Former = "entry.goal";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Holds the permission named after the present name, and the one named after the former.
    private static readonly ClaimsPrincipal MayCall = OperationEntryHost.User("ed", [Present]);
    private static readonly ClaimsPrincipal OldGrant = OperationEntryHost.User("rita", [Former]);

    public static TheoryData<string> Transports => ["operation wire", "MCP", "JSON-RPC", "agent", "connection", "dispatch by name"];

    [Theory]
    [MemberData(nameof(Transports))]
    public async Task Spec0161_FR021_ACallUnderTheFormerName_IsAnsweredAsUnderThePresentOne(string transport) {
        await using var host = await Host.StartAsync(MayCall);

        (await host.CallAsync(transport, Former)).Should().Be(await host.CallAsync(transport, Present))
            .And.Be("target ran");
        host.Runs.Ran.Should().HaveCount(2);
    }

    [Theory]
    [MemberData(nameof(Transports))]
    public async Task Spec0161_FR025_AGrantOfTheOldPermission_IsRefusedUnderTheFormerName(string transport) {
        await using var host = await Host.StartAsync(OldGrant);

        (await host.CallAsync(transport, Former)).Should().Be(await host.CallAsync(transport, Present))
            .And.Be("forbidden");
        host.Runs.Ran.Should().BeEmpty();
    }

    [Theory]
    [InlineData("operation wire")]
    [InlineData("MCP")]
    [InlineData("JSON-RPC")]
    [InlineData("agent")]
    [InlineData("connection")]
    public async Task Spec0161_FR024_CallsUnderTheFormerName_AreCountedByBothNames(string transport) {
        await using var host = await Host.StartAsync(MayCall);
        using var meter = new MeterCollector(HandlerTelemetry.MeterName);

        await host.CallAsync(transport, Present);
        await host.CallAsync(transport, Former);

        var counted = meter.Measurements.Where(static m => m.InstrumentName == "elarion.operation.former_name_calls")
            .Should().ContainSingle().Subject;
        counted.HasTag("elarion.operation", Present).Should().BeTrue();
        counted.HasTag("elarion.operation.former_name", Former).Should().BeTrue();
    }

    // FR-021: a call is recorded under the present name; the tag says that it came under another.
    [Fact]
    public async Task Spec0161_FR021_TheSpanOfACallUnderTheFormerName_NamesThePresentOneAndTheFormer() {
        await using var host = await Host.StartAsync(MayCall);
        using var spans = new ActivityCollector(JsonRpcTelemetry.ActivitySourceName);

        await host.CallAsync("JSON-RPC", "ENTRY.Goal");

        var span = spans.Activities.Should().ContainSingle(span => Equals(span.GetTag("rpc.method"), Present)).Subject;
        span.GetTag("elarion.operation.former_name").Should().Be(Former, "the declared name is bounded, what a caller types is not");
    }

    [Fact]
    public async Task Spec0161_FR022_ListsOfOperations_ShowThePresentNameOnly() {
        await using var host = await Host.StartAsync(MayCall);

        (await host.ToolNamesAsync()).Should().Equal("entry_target");
        host.App.Services.GetRequiredService<OperationDispatcher>().AllRoutes.Should().ContainSingle()
            .Which.Name.Should().Be(Present);
        host.App.Services.GetRequiredService<IApiDescriptionGroupCollectionProvider>().ApiDescriptionGroups.Items
            .SelectMany(static group => group.Items).Select(static api => api.RelativePath)
            .Should().OnlyContain(static path => path == "rpc/entry.target").And.NotBeEmpty();
        host.Endpoints.Where(static endpoint => endpoint.RoutePattern.RawText == "/rpc/entry.goal").Should().ContainSingle()
            .Which.Metadata.GetMetadata<IEndpointNameMetadata>().Should().BeNull();
    }

    [Fact]
    public void Spec0161_FR022_TheSchema_NamesTheFormerOnes() {
        using var schema = JsonDocument.Parse(OperationSchemaExporter.Generate(Dispatcher()));

        var methods = schema.RootElement.GetProperty("methods");
        methods.EnumerateObject().Should().ContainSingle().Which.Name.Should().Be(Present);
        methods.GetProperty(Present).GetProperty("aliases").EnumerateArray().Select(static name => name.GetString())
            .Should().Equal(Former);
    }

    [Fact]
    public async Task Spec0161_TheFormerUrl_RefusesWhatThePresentOneRefuses() {
        await using var host = await Host.StartAsync(MayCall);

        using var query = new HttpRequestMessage(new HttpMethod("QUERY"), "/rpc/" + Former) { Content = Json("{}") };
        using var asQuery = await host.Client.SendAsync(query, Ct);
        using var asText = await host.Client.PostAsync("/rpc/" + Former, new StringContent("{}", Encoding.UTF8, "text/plain"), Ct);

        asQuery.StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
        asText.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
    }

    [Theory]
    [InlineData("entry.relay", "*'entry.target'*'Entry.Relay'*'entry.relay'*")]
    [InlineData("entry.target", "*'entry.target'*'entry.target'*")]
    public void Spec0161_FR023_AFormerNameThatIsAPresentName_FailsTheStart(string alias, string message) {
        var dispatcher = new OperationDispatcher()
            .Map<Target.Command, string>(Present, aliases: [alias == Present ? alias : "Entry.Relay"])
            .Map<Relay.Command, string>("entry.relay");

        var freeze = () => dispatcher.Freeze();

        freeze.Should().Throw<InvalidOperationException>().WithMessage(message);
    }

    [Fact]
    public void Spec0161_FR023_AFormerNameOfTwoOperations_FailsTheStart() {
        var dispatcher = new OperationDispatcher()
            .Map<Target.Command, string>(Present, aliases: ["entry.goal"])
            .Map<Relay.Command, string>("entry.relay", aliases: ["entry.Goal"]);

        var freeze = () => dispatcher.Freeze();

        freeze.Should().Throw<InvalidOperationException>().WithMessage("*'entry.target'*'entry.relay'*'entry.Goal'*");
    }

    // The tool names are derived, so two operations whose names differ can still give one.
    [Fact]
    public void AFormerToolNameThatAnotherToolHas_FailsTheRegistration() {
        var register = () => new ServiceCollection().AddElarionMcp(new RpcMcpMetadataSource([
            new RpcMcpMethodMetadata { MethodName = Present, RequestType = typeof(Target.Command), Aliases = [Former] },
            new RpcMcpMethodMetadata { MethodName = "entry_goal", RequestType = typeof(Relay.Command) }
        ]), static mcp => mcp.Operations(Present, "entry_goal").ServerName = "Test");

        register.Should().Throw<InvalidOperationException>().WithMessage("*'entry_goal'*'entry.goal'*'entry.target'*");
    }

    private static OperationDispatcher Dispatcher() {
        return new OperationDispatcher().Map<Target.Command, string>(Present, aliases: [Former]).Freeze();
    }

    private static StringContent Json(string body) {
        return new StringContent(body, Encoding.UTF8, "application/json");
    }

    /// <summary>One host with every transport that routes by name, whose every request is <c>user</c>'s.</summary>
    private sealed class Host(WebApplication app, ClaimsPrincipal user) : IAsyncDisposable {
        public WebApplication App => app;

        public HttpClient Client { get; } = new() { BaseAddress = new Uri(app.Urls.First()) };

        public HandlerRuns Runs => app.Services.GetRequiredService<HandlerRuns>();

        public IReadOnlyList<RouteEndpoint> Endpoints =>
            [.. ((IEndpointRouteBuilder)app).DataSources.SelectMany(static source => source.Endpoints).OfType<RouteEndpoint>()];

        public static async Task<Host> StartAsync(ClaimsPrincipal user) {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            builder.Services.AddSingleton<HandlerRuns>();
            builder.Services.AddSingleton(new RelayCall(static (_, _) => ValueTask.FromResult("")));
            builder.Services.AddElarionClaimsCurrentUser();
            builder.Services.AddElarionAuthorization();
            builder.Services.AddElarionHandlerSender();
            builder.Services.AddElarionOperationAdmission();
            OperationEntryTestsModuleElarionModuleServices.ConfigureDefaultServices(builder.Services);
            // The test's operations are in no source-generated context.
            builder.Services.ConfigureElarionJson(static json => json.EnableReflectionFallback = true);
            builder.Services.AddEndpointsApiExplorer();
            builder.Services.AddSingleton(Dispatcher());
            builder.Services.AddElarionOperations();
            builder.Services.AddElarionMcp(new RpcMcpMetadataSource([
                new RpcMcpMethodMetadata { MethodName = Present, RequestType = typeof(Target.Command), Aliases = [Former] }
            ]), static mcp => mcp.Operations(Present).ServerName = "Test");

            var app = builder.Build();
            app.Use((context, next) => {
                context.User = user;
                return next(context);
            });
            app.UseElarion();
            app.MapElarionOperations();
            app.MapElarionMcp();
            await app.StartAsync(Ct);
            return new Host(app, user);
        }

        /// <summary>What the operation answered through the transport, or the code of the error that refused it.</summary>
        public async Task<string> CallAsync(string transport, string operation) {
            var services = app.Services;
            var json = services.GetRequiredService<IElarionJsonSerialization>().Options;
            var dispatcher = services.GetRequiredService<OperationDispatcher>();
            switch (transport) {
                case "operation wire": {
                    using var response = await Client.PostAsync("/rpc/" + operation, Json("{}"), Ct);
                    using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
                    return response.IsSuccessStatusCode
                        ? body.RootElement.GetString()!
                        : body.RootElement.GetProperty("code").GetString()!;
                }
                case "MCP": {
                    await using var client = await McpAsync();
                    var result = await client.CallToolAsync(operation.Replace('.', '_'), cancellationToken: Ct);
                    return result.IsError is true
                        ? result.StructuredContent!.Value.GetProperty("code").GetString()!
                        : JsonSerializer.Deserialize<string>(result.Content.OfType<TextContentBlock>().Single().Text, json)!;
                }
                case "JSON-RPC": {
                    await using var scope = services.CreateDispatchScope(OperationEntryHost.Caller(user));
                    var response = await new JsonRpcDispatcher(dispatcher, json).DispatchAsync(
                        new Elarion.JsonRpc.JsonRpcRequest { Jsonrpc = "2.0", Method = operation }, scope.ServiceProvider, Ct);
                    return response.Error is { } error ? ((RpcErrorData)error.Data!).Code : (string)response.Result!;
                }
                case "agent": {
                    var result = await RpcToolInvoker.InvokeAsync(dispatcher, OperationTransports.Agent, operation, null, services,
                        json, OperationEntryHost.Caller(user), Ct);
                    return result.IsError ? result.ErrorData!.Code : JsonSerializer.Deserialize<string>(result.Text, json)!;
                }
                case "connection": {
                    await using var invoker = new ConnectionOperationInvoker(services, OperationEntryHost.Connection(user));
                    return Answer(await invoker.InvokeNamedAsync(dispatcher, operation, new Target.Command(), Ct));
                }
                default: {
                    await using var scope = services.CreateDispatchScope(OperationEntryHost.Caller(user));
                    return Answer(await dispatcher.DispatchAsync(operation, new Target.Command(), scope.ServiceProvider, Ct));
                }
            }
        }

        public async Task<IReadOnlyList<string>> ToolNamesAsync() {
            await using var client = await McpAsync();
            return [.. (await client.ListToolsAsync(cancellationToken: Ct)).Select(static tool => tool.Name)];
        }

        private Task<McpClient> McpAsync() {
            return McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions {
                Endpoint = new Uri(Client.BaseAddress!, "/mcp"), TransportMode = HttpTransportMode.StreamableHttp
            }, NullLoggerFactory.Instance), cancellationToken: Ct);
        }

        private static string Answer(Result<object> result) {
            return result.IsSuccess ? (string)result.Value : result.Error.Code;
        }

        public async ValueTask DisposeAsync() {
            Client.Dispose();
            await app.StopAsync(CancellationToken.None);
            await app.DisposeAsync();
        }
    }
}
