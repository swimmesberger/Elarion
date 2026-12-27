namespace Elarion.Abstractions.Connections;

/// <summary>
/// The codes of a client call that has no answer. The first three mean that the client did nothing of it, so asking again
/// is safe; after the other two it may have done something.
/// </summary>
public static class ClientCallErrorCodes {
    /// <summary>
    /// No node has such a connection that is ready for calls. On a host with several nodes that lacks the package
    /// <c>Elarion.Connections.PostgreSql</c> it is also the answer for a client on another node.
    /// </summary>
    public const string NotConnected = "client.not_connected";

    /// <summary>Other calls took the whole time, or too many wait already.</summary>
    public const string Busy = "client.busy";

    /// <summary>The connection's protocol has no calls, or the client answered that it does not know this one.</summary>
    public const string CallUnsupported = "client.call_unsupported";

    /// <summary>The client answered with an error; the message is what it said, at most 500 characters.</summary>
    public const string CallFailed = "client.call_failed";

    /// <summary>It was sent and no usable answer came: the client may have done it.</summary>
    public const string NoAnswer = "client.no_answer";
}
