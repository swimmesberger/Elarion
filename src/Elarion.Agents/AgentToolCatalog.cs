using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Elarion.Abstractions;
using Elarion.Abstractions.Dispatch;
using Elarion.Abstractions.Previews;
using Elarion.Abstractions.Serialization;
using Elarion.JsonRpc.Mcp;

namespace Elarion.Agents;

/// <summary>An operation an agent may call (ADR-0207): its tool name, description, input schema and kind.</summary>
public sealed record AgentTool {
    /// <summary>The name the model calls it by: the operation name with dots as underscores, unless overridden.</summary>
    public required string Name { get; init; }

    /// <summary>The operation it runs, for example <c>notes.create</c>.</summary>
    public required string Operation { get; init; }

    /// <summary>The description the model reads.</summary>
    public required string Description { get; init; }

    /// <summary>
    /// The JSON Schema of its arguments, with the request's DataAnnotations as keywords and without the member for the
    /// answers to its <see cref="Decisions"/>, which are the user's.
    /// </summary>
    public required JsonElement InputSchema { get; init; }

    /// <summary>Whether the operation is a query; a query changes nothing.</summary>
    public bool IsQuery { get; init; }

    /// <summary>
    /// Whether the operation is a previewable command (<see cref="IPreviewableRequest"/>) whose preview members the
    /// request and the outcome carry in JSON; without them a preview cannot be asked for, and the call would write.
    /// </summary>
    public bool IsPreviewable { get; init; }

    /// <summary>
    /// The failures the operation declares as decisions the person makes (<c>[RequiresDecision]</c>), by code, with their
    /// options' wire names and whether each item is decided on its own.
    /// </summary>
    public IReadOnlyDictionary<string, DecisionContract> Decisions { get; init; } =
        new Dictionary<string, DecisionContract>(StringComparer.Ordinal);

    /// <summary>
    /// The wire name of the member the operation reads the user's answers from, or <see langword="null"/> when it takes
    /// none: set when it has <see cref="Decisions"/> or its request implements <see cref="IDecidingRequest"/>.
    /// </summary>
    internal string? DecisionsMember { get; init; }

    /// <summary>The wire names of the preview members, or <see langword="null"/> when it is not previewable.</summary>
    internal AgentPreviewMembers? PreviewMembers { get; init; }
}

/// <summary>The wire names a previewable command's preview is asked for and committed with.</summary>
/// <param name="Preview">The request's <see cref="IPreviewableRequest.Preview"/>.</param>
/// <param name="Fingerprint">The request's <see cref="IPreviewableRequest.PreviewFingerprint"/>.</param>
/// <param name="OutcomeFingerprint">The outcome's <see cref="IPreviewOutcome{TSelf}.PreviewFingerprint"/>.</param>
internal sealed record AgentPreviewMembers(string Preview, string Fingerprint, string OutcomeFingerprint);

/// <summary>
/// The operations each agent may call (ADR-0207 decision 1): the operations whose transports include
/// <see cref="OperationTransports.Agent"/>, chosen by the agent's selection.
/// </summary>
/// <remarks>
/// The descriptions come from the generated tool metadata, which describes MCP and agent tools alike; the input schema
/// is reflected from the request type as MCP's is (ADR-0207 decision 2), less the member for the user's decisions, which
/// an MCP client's caller may answer and a model may not. A catalogue is computed once per agent.
/// </remarks>
public sealed class AgentToolCatalog {
    private readonly OperationDispatcher _dispatcher;
    private readonly IRpcMcpMetadataSource? _metadata;
    private readonly JsonSerializerOptions _json;
    private readonly ConcurrentDictionary<string, IReadOnlyList<AgentTool>> _byAgent = new(StringComparer.Ordinal);

    /// <summary>Creates the catalogue over the application's dispatcher.</summary>
    /// <param name="dispatcher">The application's handler dispatcher.</param>
    /// <param name="json">The framework's JSON options.</param>
    /// <param name="metadata">The generated tool metadata, or <see langword="null"/> when no operation has any.</param>
    public AgentToolCatalog(OperationDispatcher dispatcher, IElarionJsonSerialization json,
        IRpcMcpMetadataSource? metadata = null) {
        _dispatcher = dispatcher;
        _metadata = metadata;
        _json = json.Options;
    }

    /// <summary>Returns the tools of an agent, ordered by name.</summary>
    /// <param name="agent">The agent.</param>
    /// <returns>Its tools; empty when its selection chooses nothing.</returns>
    /// <exception cref="InvalidOperationException">Two chosen operations get the same tool name.</exception>
    public IReadOnlyList<AgentTool> For(AgentDefinition agent) {
        ArgumentNullException.ThrowIfNull(agent);
        return _byAgent.GetOrAdd(agent.Name, static (_, state) => state.Catalog.Build(state.Agent.Tools),
            (Catalog: this, Agent: agent));
    }

    private IReadOnlyList<AgentTool> Build(ToolSelection selection) {
        if (selection.IsEmpty)
            return [];

        var tools = new List<AgentTool>();
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var route in _dispatcher.RoutesFor(OperationTransports.Agent).OrderBy(static r => r.Name, StringComparer.Ordinal)) {
            if (!selection.Chooses(route.Name, route.Client?.Module, route.Client?.Tags?.Keys))
                continue;

            var metadata = _metadata?.Get(route.Name);
            var toolName = metadata?.ToolName is { Length: > 0 } overridden ? overridden : route.Name.Replace('.', '_');
            if (!names.TryAdd(toolName, route.Name))
                throw new InvalidOperationException(
                    $"The agent tool name '{toolName}' is produced by both '{names[toolName]}' and '{route.Name}'; give one a " +
                    "[McpTool(ToolName = ...)], or leave one out of the agent's selection.");

            var request = _json.GetTypeInfo(route.RequestType);
            var decisions = route.Errors?.Where(static e => e.Decision is not null)
                                .ToDictionary(static e => e.Code, static e => e.Decision!, StringComparer.Ordinal)
                            ?? new Dictionary<string, DecisionContract>(StringComparer.Ordinal);
            var decisionsMember = decisions.Count > 0 || typeof(IDecidingRequest).IsAssignableFrom(route.RequestType)
                ? Member(request, nameof(IDecidingRequest.Decisions))?.Name ?? "decisions"
                : null;
            var previewMembers = PreviewMembers(route, request);
            var inputSchema = RpcMcpInputSchema.Build(request, metadata?.Parameters ?? []);

            tools.Add(new AgentTool {
                Name = toolName,
                Operation = route.Name,
                Description = metadata?.Description ?? route.Name,
                InputSchema = decisionsMember is null ? inputSchema : Without(inputSchema, decisionsMember),
                IsQuery = typeof(IQuery).IsAssignableFrom(route.RequestType),
                IsPreviewable = previewMembers is not null,
                Decisions = decisions,
                DecisionsMember = decisionsMember,
                PreviewMembers = previewMembers
            });
        }

        return tools;
    }

    /// <summary>The user's answer to a decision, as the operation's request reads it.</summary>
    internal JsonNode ToJson(DecisionAnswer answer) {
        return JsonSerializer.SerializeToNode(answer, _json.GetTypeInfo(typeof(DecisionAnswer)))!;
    }

    // Null unless a caller can send both members and read the outcome's: a preview asked for under a name the request does
    // not read would run the command for real, before anybody approved it.
    private AgentPreviewMembers? PreviewMembers(OperationRoute route, JsonTypeInfo request) {
        if (!typeof(IPreviewableRequest).IsAssignableFrom(route.RequestType))
            return null;

        return Member(request, nameof(IPreviewableRequest.Preview)) is { } preview && CanBeSent(preview) &&
               Member(request, nameof(IPreviewableRequest.PreviewFingerprint)) is { } fingerprint && CanBeSent(fingerprint) &&
               Member(_json.GetTypeInfo(route.ResponseType), nameof(IPreviewableRequest.PreviewFingerprint)) is { Get: not null } stamp
            ? new AgentPreviewMembers(preview.Name, fingerprint.Name, stamp.Name)
            : null;
    }

    // From the serializer's contract, as the schema export reads it, so a naming policy and a [JsonPropertyName] are honored.
    private static JsonPropertyInfo? Member(JsonTypeInfo type, string name) {
        return type.Properties.FirstOrDefault(p => p.AttributeProvider is MemberInfo member && member.Name == name);
    }

    // The contract also lists a member with [JsonIgnore] and one without a setter; neither is read from a call.
    private static bool CanBeSent(JsonPropertyInfo member) {
        return member.Set is not null || member.AssociatedParameter is not null;
    }

    private static JsonElement Without(JsonElement schema, string member) {
        var node = JsonObject.Create(schema)!;
        node["properties"]?.AsObject().Remove(member);
        using var document = JsonDocument.Parse(node.ToJsonString());
        return document.RootElement.Clone();
    }
}
