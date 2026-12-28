using System.Text.Json;
using Elarion.Abstractions.Messaging;

namespace Elarion.Abstractions.Connections;

/// <summary>
/// A client command ended, whatever way: published once, in the transaction that notes the end, and consumed in the tenant of
/// the command.
/// </summary>
/// <example>
/// <code>
/// [ConsumeEvent]
/// public async ValueTask HandleAsync(ClientCommandEnded e, CancellationToken ct) {
///     if (e is { Name: "kiosk.update", State: ClientCommandState.Failed }) await alarms.RaiseAsync(e.PrincipalId, e.Error, ct);
/// }
/// </code>
/// </example>
public sealed record ClientCommandEnded : IIntegrationEvent {
    /// <summary>The command's id.</summary>
    public required Guid CommandId { get; init; }

    /// <summary>The principal it was for.</summary>
    public required string PrincipalId { get; init; }

    /// <summary>The name it was declared with.</summary>
    public required string Name { get; init; }

    /// <summary>How it ended.</summary>
    public required ClientCommandState State { get; init; }

    /// <summary>What the client answered.</summary>
    public JsonElement? Result { get; init; }

    /// <summary>Why it failed, in the client's words.</summary>
    public string? Error { get; init; }

    /// <summary>When it ended.</summary>
    public required DateTimeOffset EndedAt { get; init; }
}
