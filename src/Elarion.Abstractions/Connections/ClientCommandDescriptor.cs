using System.ComponentModel;

namespace Elarion.Abstractions.Connections;

/// <summary>
/// One client command the application declares. The generated registration of a module adds it for each record marked with
/// <see cref="ClientCommandAttribute"/>; application code does not.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed record ClientCommandDescriptor {
    /// <summary>The name the client knows it by.</summary>
    public required string Name { get; init; }

    /// <summary>The record with the arguments.</summary>
    public required Type Type { get; init; }

    /// <summary>The type of the result the client brings back, or <see langword="null"/> when the command names none.</summary>
    public Type? ResultType { get; init; }

    /// <summary>How long it may wait until the client begins.</summary>
    public required TimeSpan Expires { get; init; }

    /// <summary>How long it may take once the client said it is running.</summary>
    public required TimeSpan RunsFor { get; init; }

    /// <summary>Whether sending it cancels the principal's waiting commands of the same name.</summary>
    public bool Replace { get; init; }
}
