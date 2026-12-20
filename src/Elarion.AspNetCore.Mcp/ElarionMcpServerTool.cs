using System.Buffers;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Elarion.Abstractions;
using Elarion.Abstractions.Dispatch;
using Elarion.JsonRpc.Mcp;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Elarion.AspNetCore.Mcp;

/// <summary>
/// An <see cref="McpServerTool"/> that proxies a single registered operation through the shared
/// <see cref="OperationDispatcher"/> (filtered to <see cref="OperationTransports.Mcp"/>) via <see cref="RpcToolInvoker"/>.
/// </summary>
/// <remarks>
/// The dispatcher is resolved from DI at invocation time so the configured singleton (with logging) is used.
/// <see cref="RpcToolInvoker"/> owns the per-call service scope, so scoped services (e.g. a pooled EF Core
/// <c>DbContext</c>) are managed exactly as on the JSON-RPC endpoint.
/// </remarks>
internal sealed class ElarionMcpServerTool : McpServerTool {
    private readonly string _methodName;
    private readonly bool _includeErrorDetails;

    /// <inheritdoc />
    public override Tool ProtocolTool { get; }

    /// <inheritdoc />
    public override IReadOnlyList<object> Metadata { get; }

    internal ElarionMcpServerTool(string methodName, Tool protocolTool, bool includeErrorDetails) {
        _methodName = methodName;
        ProtocolTool = protocolTool;
        _includeErrorDetails = includeErrorDetails;
        Metadata = [];
    }

    /// <inheritdoc />
    public override async ValueTask<CallToolResult> InvokeAsync(
        RequestContext<CallToolRequestParams> request,
        CancellationToken cancellationToken = default) {
        // request.Services is the SDK's per-call scope (McpServerOptions.ScopeRequests defaults to true),
        // derived from the session/app-root provider — NOT the HTTP request scope, so the request-scope
        // current-user snapshot is unreachable here. RpcToolInvoker scopes again so isolation holds even if a
        // host disabled ScopeRequests; either way the per-message principal (below) is the current-user source.
        var services = request.Services
                       ?? throw new InvalidOperationException("MCP request has no service provider.");
        var mcp = services.GetRequiredService<McpDispatcher>();
        var dispatcher = mcp.Inner;
        var jsonOptions = mcp.SerializerOptions;

        // Convert the MCP argument dictionary into a JSON object for the dispatcher. The document is kept alive
        // for the whole dispatch call (deserialization happens during DispatchAsync), then disposed.
        var arguments = request.Params?.Arguments;
        using var argumentsDocument = arguments is { Count: > 0 } ? ArgumentsDocument(arguments) : null;

        // Capture the per-message principal (RequestContext.User, stamped by the Streamable-HTTP transport on
        // each message) so the per-call scope's ICurrentUser resolves. This is the correct source for MCP in
        // both stateful and stateless modes — the call scope can't reach the HTTP request-scope snapshot.
        var context = new DispatchScopeContext();
        if (request.User is { } user) context.Set<ClaimsPrincipal>(user);

        var result = await RpcToolInvoker.InvokeAsync(
            dispatcher, OperationTransports.Mcp, _methodName, argumentsDocument?.RootElement, services, jsonOptions,
            context, cancellationToken);

        return ToCallToolResult(result, jsonOptions);
    }

    // The MCP arguments as one JSON object, written member by member: the values are JSON already, so nothing is
    // serialized through metadata, and the names are the caller's (Elarion sets no dictionary key policy).
    private static JsonDocument ArgumentsDocument(IEnumerable<KeyValuePair<string, JsonElement>> arguments) {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer)) {
            writer.WriteStartObject();
            foreach (var (name, value) in arguments) {
                writer.WritePropertyName(name);
                value.WriteTo(writer);
            }

            writer.WriteEndObject();
        }

        return JsonDocument.Parse(buffer.WrittenMemory);
    }

    internal CallToolResult ToCallToolResult(RpcToolResult result, JsonSerializerOptions jsonOptions) {
        if (!result.IsError)
            return new CallToolResult {
                Content = [new TextContentBlock { Text = result.Text }]
            };

        var callResult = new CallToolResult {
            IsError = true,
            Content = [new TextContentBlock { Text = result.Text }]
        };

        if (_includeErrorDetails) {
            // The structured content is the same { code, data?, reference? } shape every transport carries: the
            // stable error code plus the typed payload, serialized by its runtime type with the dispatcher's options,
            // and an unexpected error's support reference.
            var details = new JsonObject();
            if (result.ErrorData is { } errorData) {
                details["code"] = errorData.Code;
                if (errorData.Data is { } data)
                    details["data"] = JsonSerializer.SerializeToNode(data, jsonOptions.GetTypeInfo(data.GetType()));
                if (errorData.Reference is { } reference)
                    details["reference"] = reference;
            }

            // CallToolResult.StructuredContent is a JsonElement; clone so it owns its memory after the document is disposed.
            using var detailsDocument = JsonDocument.Parse(details.ToJsonString(jsonOptions));
            callResult.StructuredContent = detailsDocument.RootElement.Clone();
        }

        return callResult;
    }
}
