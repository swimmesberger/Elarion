using System.Text.Json;
using System.Text.Json.Serialization;
using Elarion.Abstractions.ClientEvents;

namespace Elarion.ClientEvents;

/// <summary>
/// A client event as a hint between the nodes (ADR-0300): a <see cref="ClientEventEnvelope"/> as JSON, on a channel of its own.
/// </summary>
/// <remarks>
/// Nodes of two builds read each other's texts during a deployment, so the channel and the names stay. The scope travels as
/// <c>ScopeKind</c>, the number of its <see cref="ClientEventScopeKind"/>, and <c>ScopeValue</c>, its value (user id, resource key or
/// tenant id; absent for <c>Global</c> and <c>NoTenant</c>). Kinds are only ever added: a node that reads a kind it does not know
/// drops that one event.
/// </remarks>
internal sealed record ClientEventHint {
    /// <summary>The channel of the hints.</summary>
    internal const string Channel = "elarion_client_events";

    public required Guid Id { get; init; }

    public required string Topic { get; init; }

    public required int ScopeKind { get; init; }

    public string? ScopeValue { get; init; }

    public required string Payload { get; init; }

    public static string Serialize(ClientEventEnvelope envelope) {
        return JsonSerializer.Serialize(
            new ClientEventHint {
                Id = envelope.Id,
                Topic = envelope.Topic,
                ScopeKind = (int)envelope.Scope.Kind,
                ScopeValue = envelope.Scope.Value,
                Payload = envelope.Payload
            },
            ClientEventHintJsonContext.Default.ClientEventHint);
    }

    public static bool TryDeserialize(string payload, out ClientEventEnvelope? envelope) {
        try {
            var parsed = JsonSerializer.Deserialize(
                payload, ClientEventHintJsonContext.Default.ClientEventHint);
            if (parsed is { Topic.Length: > 0, Payload: not null } && TryCreateScope(parsed, out var scope)) {
                envelope = new ClientEventEnvelope {
                    Id = parsed.Id,
                    Topic = parsed.Topic,
                    Scope = scope,
                    Payload = parsed.Payload
                };
                return true;
            }
        }
        catch (JsonException) {
            // Fall through to the failure result; the caller logs the malformed payload.
        }

        envelope = null;
        return false;
    }

    private static bool TryCreateScope(ClientEventHint parsed, out ClientEventScope scope) {
        switch ((ClientEventScopeKind)parsed.ScopeKind) {
            case ClientEventScopeKind.Global:
                scope = ClientEventScope.Global;
                return true;
            case ClientEventScopeKind.User when parsed.ScopeValue is { Length: > 0 } userId:
                scope = ClientEventScope.User(userId);
                return true;
            case ClientEventScopeKind.Resource when parsed.ScopeValue is { Length: > 0 } key:
                scope = ClientEventScope.Resource(key);
                return true;
            case ClientEventScopeKind.Tenant when parsed.ScopeValue is { Length: > 0 } tenantId:
                scope = ClientEventScope.Tenant(tenantId);
                return true;
            case ClientEventScopeKind.NoTenant:
                scope = ClientEventScope.NoTenant;
                return true;
            default:
                // A kind this build does not know (a newer node's) or a kind without its value: the event cannot
                // be routed, so it is dropped — a client event may be lost by definition (ADR-0240).
                scope = default;
                return false;
        }
    }
}

[JsonSerializable(typeof(ClientEventHint))]
internal sealed partial class ClientEventHintJsonContext : JsonSerializerContext;
