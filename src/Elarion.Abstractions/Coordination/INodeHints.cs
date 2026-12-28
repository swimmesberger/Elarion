namespace Elarion.Abstractions.Coordination;

/// <summary>
/// The hints between the nodes of a host (ADR-0300): a short text sent on a channel reaches everything that listens on that
/// channel, on every node, the sender's own included. A hint says that something changed. It is how a node tells the others
/// to look now, and no package opens a connection of its own for that.
/// </summary>
/// <remarks>
/// <para>
/// There is always one. A host is one node until <c>Elarion:SeveralNodes</c> says that it has several, and then its hints
/// stay in the process and cost nothing. With the setting, PostgreSQL carries them. An application that registers an
/// implementation of its own replaces both.
/// </para>
/// <para>
/// <b>Which way to send.</b> What a poll would find as well (work in a queue, a row of a journal) is sent after the commit,
/// with <see cref="Send"/>: a lost hint costs a polling interval. What nobody would find otherwise (an eviction, a changed
/// setting) goes with the commit, through <see cref="ICommitHints"/>.
/// </para>
/// <para>
/// A node hears the hints in the order in which they were sent and their commits happened, whatever their channels.
/// </para>
/// </remarks>
public interface INodeHints {
    /// <summary>
    /// Whether hints reach other nodes. <see langword="false"/> on a host of one node, where nobody else needs to be asked or
    /// told: whoever would write or wait for other nodes looks here first.
    /// </summary>
    bool ReachesOtherNodes { get; }

    /// <summary>
    /// Sends <paramref name="text"/> on <paramref name="channel"/> and returns at once. An equal text on the same channel that
    /// still waits to be sent goes once. A send that fails is tried again for a minute.
    /// </summary>
    /// <param name="channel">The channel: a short name, the same on every node.</param>
    /// <param name="text">What changed: at most 7,999 bytes, without a NUL character.</param>
    /// <exception cref="ArgumentException">The channel or the text cannot be sent.</exception>
    void Send(string channel, string text);

    /// <summary>
    /// Sends as <see cref="Send"/> does. The task ends when the text has left this node, and after two seconds at the latest: it is then
    /// tried again all the same, and this node's own listeners have been told, who may hear it twice. The task does not fail.
    /// </summary>
    /// <param name="channel">The channel.</param>
    /// <param name="text">What changed.</param>
    /// <param name="commit">
    /// A commit that is under way. The text is sent once it ends with <see langword="true"/>, and never when it ends with
    /// <see langword="false"/>. <see cref="CatchUpAsync"/> on this node waits for it.
    /// </param>
    /// <exception cref="ArgumentException">The channel or the text cannot be sent.</exception>
    Task SendAsync(string channel, string text, Task<bool>? commit = null);

    /// <summary>
    /// Tells <paramref name="listener"/> every text that arrives on <paramref name="channel"/>, until the returned handle is
    /// disposed.
    /// </summary>
    /// <param name="channel">The channel.</param>
    /// <param name="listener">What is told.</param>
    /// <returns>The subscription; dispose it to stop listening.</returns>
    /// <exception cref="ArgumentException">The channel cannot be listened on.</exception>
    IAsyncDisposable Listen(string channel, INodeHintListener listener);

    /// <summary>
    /// Waits until this node has heard every hint that was out before the call, on any node: what went with a commit, and what
    /// a <see cref="SendAsync"/> that has ended sent. Callers that wait at the same time share one question to the database, and
    /// on a host of one node there is none.
    /// </summary>
    /// <param name="cancellationToken">Cancels the wait of this caller.</param>
    /// <returns>
    /// <see langword="false"/> when the node does not hear the others at the moment, or got no answer in time, about two seconds: it
    /// then knows nothing about what it may have missed, and its listeners have been told so. Also when a commit that is under way
    /// does not end in that time.
    /// </returns>
    ValueTask<bool> CatchUpAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// What listens on a channel (<see cref="INodeHints.Listen"/>). Its calls must return quickly and must not wait for anything;
/// several may come at the same time.
/// </summary>
public interface INodeHintListener {
    /// <summary>A text arrived on the channel.</summary>
    /// <param name="text">The text as it was sent. A node of another build may have sent it: ignore what cannot be read.</param>
    void Received(string text);

    /// <summary>
    /// From now on the node hears the channel, for the first time or again. Hints sent before are lost, so a listener looks at
    /// everything a hint could have named.
    /// </summary>
    void Listening();

    /// <summary>
    /// From now on the node may miss hints, until <see cref="Listening"/> is called. Whoever answers from what the hints keep
    /// current stops doing so. A listener whose work a poll finds as well needs nothing here.
    /// </summary>
    void Interrupted() {
    }
}
