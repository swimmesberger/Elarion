using System.Text.Json;

namespace Elarion.Abstractions.Connections;

/// <summary>A client command as Elarion keeps it.</summary>
public sealed record SentClientCommand {
    /// <summary>Its id, the same each time it is given to the client.</summary>
    public required Guid Id { get; init; }

    /// <summary>The principal it is for.</summary>
    public required string PrincipalId { get; init; }

    /// <summary>The tenant the principal is in, or <see langword="null"/> for one in none.</summary>
    public string? TenantId { get; init; }

    /// <summary>The name it was declared with.</summary>
    public required string Name { get; init; }

    /// <summary>What became of it.</summary>
    public required ClientCommandState State { get; init; }

    /// <summary>Its arguments, a JSON object.</summary>
    public required JsonElement Arguments { get; init; }

    /// <summary>When <see cref="IClientCommands.SendAsync"/> was called.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>When it expires; for one that runs, when it has to be finished.</summary>
    public required DateTimeOffset ExpiresAt { get; init; }

    /// <summary>When it was first given to the client.</summary>
    public DateTimeOffset? SentAt { get; init; }

    /// <summary>When it ended.</summary>
    public DateTimeOffset? EndedAt { get; init; }

    /// <summary>What the client answered.</summary>
    public JsonElement? Result { get; init; }

    /// <summary>Why it failed, in the client's words.</summary>
    public string? Error { get; init; }
}
