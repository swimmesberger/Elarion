namespace Elarion.Sql;

/// <summary>
/// A hint between the nodes that share one database (spec 0073, ADR-0225): a name sent on a channel reaches every node
/// that listens on that channel, the sender's own included. A hint tells a node to look at the database now instead of at
/// its next poll; it carries nothing the database does not hold, and it can be lost.
/// </summary>
/// <remarks>
/// <para>
/// <c>Elarion.Sql.PostgreSql</c> implements it with <c>LISTEN</c> and <c>pg_notify</c>, so a host that names PostgreSQL has
/// it without registering anything. Under a store per tenant it runs on the tenant catalog's database, which every node
/// shares. SQLite has none: all processes on one file are on one machine, and they keep polling.
/// </para>
/// <para>
/// A hint is sent as a statement of its own on a connection of its own, never in a caller's transaction, because a
/// <c>NOTIFY</c> inside a transaction makes the commits that send one wait for each other (ADR-0225). A caller sends after
/// its commit. A hint can be lost: when a send fails, while a listener reconnects, or when the node stops. Whatever a hint
/// stands for must be found by polling as well.
/// </para>
/// </remarks>
public interface ISqlHints {
    /// <summary>
    /// Sends <paramref name="name"/> on <paramref name="channel"/> and returns at once: the caller never waits for it. At
    /// most one send is on its way per node; what is sent while one is on its way goes with the next one, and the same
    /// name on the same channel goes once. A send that fails is logged and dropped.
    /// </summary>
    /// <param name="channel">The channel: at most 63 bytes, the same text on every node.</param>
    /// <param name="name">What the hint names: a short text, well below 8,000 bytes.</param>
    /// <exception cref="ArgumentException">The channel or the name is empty or too long.</exception>
    void Send(string channel, string name);

    /// <summary>
    /// Tells <paramref name="listener"/> every name that arrives on <paramref name="channel"/> until the returned handle is
    /// disposed. A node holds one connection for all its listeners, whatever their channels; it opens it with the first
    /// listener and closes it when the last one is disposed.
    /// </summary>
    /// <param name="channel">The channel.</param>
    /// <param name="listener">What is told; its calls must return quickly, as they run on the listening connection's reads.</param>
    /// <returns>The subscription; dispose it to stop listening.</returns>
    /// <exception cref="ArgumentException">The channel is empty or too long.</exception>
    IAsyncDisposable Listen(string channel, ISqlHintListener listener);
}

/// <summary>What listens for the hints of one channel (<see cref="ISqlHints.Listen"/>).</summary>
public interface ISqlHintListener {
    /// <summary>A name arrived on the channel.</summary>
    /// <param name="name">The name as it was sent.</param>
    void Received(string name);

    /// <summary>
    /// The node listens on the channel from now on: for the first time, or again after the connection broke. Hints sent
    /// while it did not listen are lost, so a listener looks at everything a hint could have named once.
    /// </summary>
    void Listening();
}
