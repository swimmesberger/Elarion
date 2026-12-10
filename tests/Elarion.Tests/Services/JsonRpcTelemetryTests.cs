using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using AwesomeAssertions;
using Elarion.Abstractions;
using Elarion.JsonRpc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Elarion.Tests.Services;

/// <summary>
/// The spans and metrics <see cref="JsonRpcDispatcher"/> records for each message it dispatches. The dispatcher is the
/// JSON-RPC protocol without a wire (MCP and custom transports carry its messages); the operation wire does not use it.
/// </summary>
public sealed class JsonRpcTelemetryTests {
    [Fact]
    public async Task DispatchAsync_EmitsATraceSpanAndAMetricPerMessage() {
        using var activities = new ActivityCollector(JsonRpcTelemetry.ActivitySourceName);
        using var meters = new MeterCollector(JsonRpcTelemetry.MeterName);
        var dispatcher = CreateEchoDispatcher();
        await using var provider = CreateProvider();
        var ct = TestContext.Current.CancellationToken;

        await dispatcher.DispatchAsync(
            Parse("""{ "jsonrpc": "2.0", "method": "test.echo", "params": { "value": "ok" }, "id": "1" }"""),
            provider, ct);
        await dispatcher.DispatchAsync(Parse("""{ "jsonrpc": "2.0", "method": "test.missing", "id": "2" }"""),
            provider, ct);
        await dispatcher.DispatchAsync(Parse("""{ "jsonrpc": "1.0", "method": "test.echo" }"""), provider, ct);

        var spans = activities.Activities;
        spans.Should().Contain(activity =>
            activity.DisplayName == "jsonrpc test.echo" &&
            Equals(activity.GetTag("rpc.response.status_code"), "OK"));
        spans.Should().Contain(activity =>
            activity.DisplayName == "jsonrpc _unregistered" &&
            Equals(activity.GetTag("rpc.response.status_code"), "-32601"));
        spans.Should().Contain(activity =>
            Equals(activity.GetTag("rpc.response.status_code"), "-32600") &&
            Equals(activity.GetTag("jsonrpc.protocol.version"), "_invalid"));
        meters.Measurements.Should().Contain(measurement =>
            measurement.InstrumentName == "rpc.server.request.count" &&
            measurement.HasTag("rpc.system.name", "jsonrpc") &&
            measurement.HasTag("rpc.method", "test.echo") &&
            measurement.HasTag("rpc.response.status_code", "OK"));
    }

    [Fact]
    public async Task DispatchAsync_NumericId_EchoesNumericResponseId() {
        var dispatcher = CreateEchoDispatcher();
        await using var provider = CreateProvider();

        var response = await dispatcher.DispatchAsync(
            Parse("""{ "jsonrpc": "2.0", "method": "test.echo", "params": { "value": "ok" }, "id": 42 }"""),
            provider, TestContext.Current.CancellationToken);

        using var json = JsonDocument.Parse(JsonSerializer.Serialize(response, CreateJsonOptions()));
        var id = json.RootElement.GetProperty("id");
        id.ValueKind.Should().Be(JsonValueKind.Number);
        id.GetInt32().Should().Be(42);
    }

    [Fact]
    public void JsonRpcRequest_ShouldSendResponse_DistinguishesAbsentIdFromExplicitNullId() {
        var notification = Parse("""{ "jsonrpc": "2.0", "method": "test.echo" }""");
        var explicitNullId = Parse("""{ "jsonrpc": "2.0", "method": "test.echo", "id": null }""");

        notification.ShouldSendResponse.Should().BeFalse();
        explicitNullId.ShouldSendResponse.Should().BeTrue();
    }

    [Fact]
    public void JsonRpcJsonContext_SerializesNullResponseId() {
        var json = JsonSerializer.Serialize(
            JsonRpcResponse.InvalidRequest(null),
            JsonRpcJsonContext.Default.JsonRpcResponse);

        json.Should().Contain("\"id\":null");
    }

    private static JsonRpcRequest Parse(string json) {
        return JsonSerializer.Deserialize<JsonRpcRequest>(json, CreateJsonOptions())!;
    }

    private static JsonRpcDispatcher CreateEchoDispatcher() {
        return new JsonRpcDispatcher(CreateJsonOptions())
            .MapDelegate<TestRequest, TestResponse>(
                "test.echo",
                static (request, _, _) => ValueTask.FromResult<Result<TestResponse>>(new TestResponse {
                    Value = request.Value
                }))
            .Freeze();
    }

    private static ServiceProvider CreateProvider() {
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.ClearProviders());
        return services.BuildServiceProvider();
    }

    private static JsonSerializerOptions CreateJsonOptions() {
        return new JsonSerializerOptions {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            TypeInfoResolver = new DefaultJsonTypeInfoResolver()
        };
    }

    private sealed record TestRequest {
        public required string Value { get; init; }
    }

    private sealed record TestResponse {
        public required string Value { get; init; }
    }
}
