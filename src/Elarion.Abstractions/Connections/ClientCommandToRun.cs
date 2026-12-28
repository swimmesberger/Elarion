using System.Text.Json;

namespace Elarion.Abstractions.Connections;

/// <summary>A command for the client to do.</summary>
public sealed record ClientCommandToRun {
    /// <summary>Its id. A client that did the command with this id already reports its outcome again instead.</summary>
    public required Guid Id { get; init; }

    /// <summary>What to do: the name of the <see cref="ClientCommandAttribute"/>.</summary>
    public required string Name { get; init; }

    /// <summary>The arguments, a JSON object.</summary>
    public required JsonElement Arguments { get; init; }

    /// <summary>When it must have begun; for a command that runs already, when it must be finished.</summary>
    public required DateTimeOffset ExpiresAt { get; init; }

    /// <summary>How long it may take once the client reported that it is running.</summary>
    public required TimeSpan RunsFor { get; init; }
}
