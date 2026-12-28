namespace Elarion.Abstractions.Connections;

/// <summary>The limits of client commands.</summary>
public static class ClientCommandLimits {
    /// <summary>How many commands of one principal can be open at a time.</summary>
    public const int MaxOpen = 100;

    /// <summary>The largest arguments and the largest result as JSON, in bytes each.</summary>
    public const int MaxBytes = 16 * 1024;

    /// <summary>The longest error of a command.</summary>
    public const int MaxErrorLength = 500;

    /// <summary>The shortest time a command may expire after.</summary>
    public static readonly TimeSpan ShortestExpiry = TimeSpan.FromSeconds(5);

    /// <summary>The longest time a command may expire after, and may run.</summary>
    public static readonly TimeSpan LongestExpiry = TimeSpan.FromDays(30);
}
