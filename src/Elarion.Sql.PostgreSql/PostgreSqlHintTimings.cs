namespace Elarion.Sql.PostgreSql;

/// <summary>The timings of <see cref="PostgreSqlHints"/>: fixed for applications, shortened by tests.</summary>
internal sealed record PostgreSqlHintTimings {
    /// <summary>
    /// How long the listening connection is quiet before it is asked something. A connection that is dead without an error (a NAT
    /// that forgot it, a failover without a reset) neither delivers nor fails. With <see cref="ProbeTimeout"/> and the two seconds
    /// Npgsql takes to give up on a statement, a node notices it within the 15 seconds of spec 0150, FR-013.
    /// </summary>
    public TimeSpan QuietInterval { get; init; } = TimeSpan.FromSeconds(7);

    /// <summary>How long a statement on the listening connection, or one that sends, may take.</summary>
    public TimeSpan ProbeTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>How long a node waits to hear what it sent itself after it began to listen.</summary>
    public TimeSpan EchoTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>How long a caller waits, for a text to be sent or for the node to catch up.</summary>
    public TimeSpan CallerTimeout { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>How long a text that cannot be sent is tried again.</summary>
    public TimeSpan RetryFor { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>The wait before a send is tried again; it doubles up to <see cref="MaxRetryDelay"/>.</summary>
    public TimeSpan InitialRetryDelay { get; init; } = TimeSpan.FromMilliseconds(100);

    /// <summary>The longest wait between two attempts to send.</summary>
    public TimeSpan MaxRetryDelay { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>How long a node that stops goes on sending what waits.</summary>
    public TimeSpan DrainFor { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>The wait before the first reconnect after the listening connection broke.</summary>
    public TimeSpan InitialReconnectDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>The longest wait between reconnects; the wait doubles up to it.</summary>
    public TimeSpan MaxReconnectDelay { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>The defaults.</summary>
    public static readonly PostgreSqlHintTimings Default = new();
}
