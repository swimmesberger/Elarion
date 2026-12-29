using Elarion.Abstractions.Connections;

namespace Elarion.Connections;

/// <summary>
/// Brings a client call to a connection of another node. Without one <see cref="IClientCalls"/> reaches the connections of
/// its own node; <c>AddElarionPostgreSqlClientCalls</c> registers one for the nodes that share a database.
/// </summary>
public interface IClientCallRelay {
    /// <summary>Asks the other nodes for the target and waits for the answer.</summary>
    /// <remarks>
    /// The call reaches at most one connection and is sent at most once. When nobody has the target the relay answers
    /// <see cref="ClientCallOutcome.NotConnected"/> within two seconds, and when it cannot tell whether a node sent the call
    /// it answers <see cref="ClientCallOutcome.NoAnswer"/>.
    /// </remarks>
    /// <param name="request">The call.</param>
    /// <param name="cancellationToken">Ends the wait; a call not sent by then is not sent.</param>
    ValueTask<ClientCallAnswer> RelayAsync(ClientCallRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// The side of a relay on the node with the connection: whether this node has the target, and asking it.
/// </summary>
public interface IClientCallReceiver {
    /// <summary>Whether this node has a connection the target names, ready or not.</summary>
    /// <param name="target">The target of a call.</param>
    bool Holds(ClientCallTarget target);

    /// <summary>Asks a connection of this node.</summary>
    /// <param name="request">The call, with the time that is left of it.</param>
    /// <param name="beforeSend">
    /// What a codec awaits right before it sends when it let the call wait first
    /// (<see cref="ClientInvokeOptions.BeforeSend"/>); it throws an <see cref="OperationCanceledException"/> when the caller
    /// has gone in the meantime.
    /// </param>
    /// <param name="cancellationToken">Cancelled when this node stops.</param>
    /// <returns>
    /// How the call ended; <see cref="ClientCallOutcome.NotConnected"/> means that nobody was asked, so another node may be.
    /// </returns>
    ValueTask<ClientCallAnswer> ReceiveAsync(ClientCallRequest request, Func<CancellationToken, ValueTask> beforeSend,
        CancellationToken cancellationToken);
}

/// <summary>A client call on its way to another node.</summary>
public sealed record ClientCallRequest {
    /// <summary>The connection to ask.</summary>
    public required ClientCallTarget Target { get; init; }

    /// <summary>The declared name of the call.</summary>
    public required string Name { get; init; }

    /// <summary>Its arguments as JSON.</summary>
    public required string Arguments { get; init; }

    /// <summary>How long the caller waits from now.</summary>
    public required TimeSpan Timeout { get; init; }
}

/// <summary>How a client call ended on another node.</summary>
public sealed record ClientCallAnswer {
    /// <summary>How it ended.</summary>
    public required ClientCallOutcome Outcome { get; init; }

    /// <summary>
    /// The answer as JSON when it is <see cref="ClientCallOutcome.Answered"/>; <see langword="null"/> for a call without one.
    /// </summary>
    public string? Result { get; init; }

    /// <summary>What the client said when it is <see cref="ClientCallOutcome.Failed"/>, at most 500 characters.</summary>
    public string? Error { get; init; }
}

/// <summary>How a client call ended. The numbers are stable: a relay may store them.</summary>
public enum ClientCallOutcome {
    /// <summary>The client answered.</summary>
    Answered = 0,

    /// <summary>There is no such connection that is ready.</summary>
    NotConnected = 1,

    /// <summary>Other calls took its time, or too many wait.</summary>
    Busy = 2,

    /// <summary>The protocol has no calls, or the client does not know this one.</summary>
    Unsupported = 3,

    /// <summary>The client answered with an error.</summary>
    Failed = 4,

    /// <summary>It was sent and no usable answer came.</summary>
    NoAnswer = 5
}

/// <summary>What became of a client call at the connections of this node.</summary>
internal readonly record struct ClientCallReply(ClientCallOutcome Outcome) {
    /// <summary>The answer in its declared type.</summary>
    public object? Result { get; init; }

    /// <summary>What the client said when it answered with an error.</summary>
    public string? Error { get; init; }

    /// <summary>
    /// Whether no connection of this node took the call, so that one of another node may be asked: there is none, none is
    /// ready, or their protocols have no calls.
    /// </summary>
    public bool PassedOver { get; init; }
}
