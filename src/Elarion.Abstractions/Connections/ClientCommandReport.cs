using System.Text.Json;

namespace Elarion.Abstractions.Connections;

/// <summary>What a client says about a command it got.</summary>
public sealed record ClientCommandReport {
    /// <summary>The command's id.</summary>
    public required Guid Id { get; init; }

    /// <summary>
    /// <see cref="ClientCommandState.Running"/>, <see cref="ClientCommandState.Succeeded"/> or
    /// <see cref="ClientCommandState.Failed"/>.
    /// </summary>
    public required ClientCommandState State { get; init; }

    /// <summary>Its result, any JSON of at most <see cref="ClientCommandLimits.MaxBytes"/>, for one that succeeded.</summary>
    public JsonElement? Result { get; init; }

    /// <summary>Why it failed, at most <see cref="ClientCommandLimits.MaxErrorLength"/> characters.</summary>
    public string? Error { get; init; }
}
