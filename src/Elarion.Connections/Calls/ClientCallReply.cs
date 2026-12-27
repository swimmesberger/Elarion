namespace Elarion.Connections;

/// <summary>How a client call ended.</summary>
internal enum ClientCallOutcome {
    /// <summary>The client answered.</summary>
    Answered = 0,

    /// <summary>There is no such connection that is ready.</summary>
    NotConnected = 1,

    /// <summary>Other calls took its time.</summary>
    Busy = 2,

    /// <summary>The protocol has no calls, or the client does not know this one.</summary>
    Unsupported = 3,

    /// <summary>The client answered with an error.</summary>
    Failed = 4,

    /// <summary>It was sent and no usable answer came.</summary>
    NoAnswer = 5
}

/// <summary>What became of a client call at the connection it went to.</summary>
internal readonly record struct ClientCallReply(ClientCallOutcome Outcome) {
    /// <summary>The answer in its declared type.</summary>
    public object? Result { get; init; }

    /// <summary>What the client said when it answered with an error.</summary>
    public string? Error { get; init; }
}
