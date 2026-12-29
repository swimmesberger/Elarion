using Elarion.Abstractions.Coordination;

namespace Elarion.Coordination;

/// <summary>
/// What a database brings for a host with several nodes (ADR-0300). The PostgreSQL package registers one. An application that
/// wants another channel, such as Redis, registers an <see cref="INodeHints"/> and needs none of this.
/// </summary>
public interface INodeHintsProvider {
    /// <summary>
    /// The hints that travel through the database. Called once, and only when the host says that it has several nodes.
    /// <see langword="null"/> when the host named no database to connect to: the start check refuses that host and says what is
    /// missing, and until then its hints stay in the process.
    /// </summary>
    INodeHints? Create();

    /// <summary>
    /// The names of the other nodes that are connected to the database now. A node that is set up as the only one asks, to warn
    /// about a second one. Empty when it is alone and when the database cannot say.
    /// </summary>
    ValueTask<IReadOnlyList<string>> FindOtherNodesAsync(CancellationToken cancellationToken);
}
