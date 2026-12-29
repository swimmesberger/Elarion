namespace Elarion.WebhookReceivers.AspNetCore;

/// <summary>The times of spec 0160.</summary>
internal static class WebhookTimes {
    /// <summary>How far a signed time may be from now, in either direction (FR-008).</summary>
    public static readonly TimeSpan Tolerance = TimeSpan.FromMinutes(5);

    /// <summary>How long an id is remembered (FR-012). Longer than the senders we read of repeat a call by themselves.</summary>
    public static readonly TimeSpan Remembered = TimeSpan.FromDays(30);

    /// <summary>How long it is without a signed time, where the memory alone stops a webhook that somebody recorded.</summary>
    public static readonly TimeSpan RememberedWithoutTime = TimeSpan.FromDays(365);

    /// <summary>How long a call waits for another one with its id. A sender waits for some ten seconds.</summary>
    public static readonly TimeSpan WaitForOther = TimeSpan.FromSeconds(5);

    public static bool IsNow(DateTimeOffset sentAt, DateTimeOffset now) {
        return (now - sentAt).Duration() <= Tolerance;
    }
}
