namespace Elarion.Abstractions.Connections;

/// <summary>
/// Thrown by a codec from its <c>InvokeAsync</c> to say why a client call has no answer, where the exceptions of
/// <see cref="IClientConnectionSink.InvokeAsync"/> cannot: the caller of <see cref="IClientCalls"/> gets the error code that
/// belongs to <see cref="Reason"/>.
/// </summary>
/// <param name="reason">Why the call has no answer.</param>
/// <param name="message">What the client said, for <see cref="ClientCallFailureReason.Failed"/>.</param>
public sealed class ClientCallException(ClientCallFailureReason reason, string? message = null)
    : Exception(message ?? $"The client call was not answered: {reason}.") {
    /// <summary>Why the call has no answer.</summary>
    public ClientCallFailureReason Reason { get; } = reason;
}

/// <summary>Why a codec has no answer to a client call.</summary>
public enum ClientCallFailureReason {
    /// <summary>
    /// The connection does not take calls yet, for example before its handshake is over. Nothing was sent, and another
    /// connection may be asked instead.
    /// </summary>
    NotReady,

    /// <summary>Other calls are before this one and took its time, or too many wait. Nothing was sent.</summary>
    Busy,

    /// <summary>The client answered that it does not know this call.</summary>
    Unknown,

    /// <summary>The client answered with an error, which is the exception's message.</summary>
    Failed
}
