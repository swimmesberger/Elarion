namespace Elarion.Abstractions.Identity;

/// <summary>
/// Brings the id of a principal whose sign-in may have changed to every node, the sender's own included (spec 0141, ADR-0290).
/// </summary>
/// <remarks>
/// The PostgreSQL database registers one. Without any, an id reaches only the node it was given on, and the others notice within
/// a minute. An id says where to look and nothing else, so one that is lost, repeated or wrong does no harm.
/// </remarks>
public interface ISignInRelay {
    /// <summary>Sends <paramref name="userId"/> and returns at once. A send that fails is dropped.</summary>
    void Send(string userId);

    /// <summary>Tells <paramref name="listener"/> every id that arrives, until the returned handle is disposed.</summary>
    IAsyncDisposable Listen(ISignInRelayListener listener);
}

/// <summary>What listens to an <see cref="ISignInRelay"/>. Its calls return quickly.</summary>
public interface ISignInRelayListener {
    /// <summary>An id arrived.</summary>
    void Changed(string userId);

    /// <summary>The node listens from now on, for the first time or again: ids sent before may have been missed.</summary>
    void Listening();
}
