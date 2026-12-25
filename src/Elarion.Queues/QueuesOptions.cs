namespace Elarion.Queues;

/// <summary>How a node runs the messages of the queues (ADR-0268).</summary>
public sealed class QueuesOptions {
    /// <summary>Whether this node runs messages; it can send them either way.</summary>
    public bool RunWorker { get; set; } = true;

    /// <summary>How many calls of handlers run at once on this node.</summary>
    public int MaxConcurrency { get; set; } = 10;

    /// <summary>How often an idle node looks for due messages.</summary>
    public TimeSpan PollingInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>How long the messages of a node that stopped renewing stay with it.</summary>
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How long a message waits after its failed attempt, by the number of that attempt.</summary>
    public Func<int, TimeSpan> RetryDelay { get; set; } =
        static attempt => TimeSpan.FromSeconds(Math.Min(Math.Pow(2, attempt), 600) * (0.8 + Random.Shared.NextDouble() * 0.4));
}
