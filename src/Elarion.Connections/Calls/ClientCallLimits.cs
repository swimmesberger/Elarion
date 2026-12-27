namespace Elarion.Connections;

/// <summary>The bounds of a client call.</summary>
internal static class ClientCallLimits {
    /// <summary>The most bytes the arguments and the answer have as JSON.</summary>
    public const int MaxBytes = 16 * 1024;

    /// <summary>The most characters of a client's error that reach the caller.</summary>
    public const int MaxErrorLength = 500;

    /// <summary>The shortest time a caller can wait.</summary>
    public static readonly TimeSpan ShortestTimeout = TimeSpan.FromSeconds(1);

    /// <summary>The longest time a caller can wait.</summary>
    public static readonly TimeSpan LongestTimeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// What a hand-over gives up of the time it has left, so that whoever is asked can say how the call ended before the one
    /// who asks stops listening: a codec knows whether it sent the call, and its caller does not.
    /// </summary>
    public static TimeSpan Within(TimeSpan left) {
        var margin = TimeSpan.FromTicks(Math.Min(left.Ticks / 20, TimeSpan.TicksPerMillisecond * 250));
        return left - margin;
    }

    /// <summary>Cuts a client's error to what the caller may see of it.</summary>
    public static string? Cut(string? error) {
        if (error is not { Length: > MaxErrorLength }) return error;

        var length = char.IsHighSurrogate(error[MaxErrorLength - 1]) ? MaxErrorLength - 1 : MaxErrorLength;
        return error[..length];
    }
}
