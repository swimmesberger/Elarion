using System.Diagnostics.Metrics;

namespace Elarion.Identity;

/// <summary>
/// The OpenTelemetry metric of sign-ins that ended while they had something open (spec 0141, FR-022). Register
/// <see cref="MeterName"/> with the host's metrics provider.
/// </summary>
/// <remarks>The tag is the check, a set the host fixes; who it was is in the log only.</remarks>
public static class SignInTelemetry {
    /// <summary>The meter name to register with OpenTelemetry metrics.</summary>
    public const string MeterName = "Elarion.SignIns";

    /// <summary>The tag of the check's name: the name of its type.</summary>
    public const string CheckTag = "elarion.sign_in.check";

    private static readonly Meter MeterInstance = new(MeterName);

    /// <summary>Counts the connections and streams that ended, or did not open, because a check said so.</summary>
    public static readonly Counter<long> Ended =
        MeterInstance.CreateCounter<long>(
            "elarion.sign_ins.ended",
            "{sign_in}",
            "Connections and streams that ended because their sign-in no longer holds");

    /// <summary>Counts the questions a check did not answer, because it failed or took too long.</summary>
    public static readonly Counter<long> Failed =
        MeterInstance.CreateCounter<long>(
            "elarion.sign_ins.check_failed",
            "{question}",
            "Questions a sign-in check did not answer");

    internal static void RecordEnded(string check) {
        if (Ended.Enabled) Ended.Add(1, new KeyValuePair<string, object?>(CheckTag, check));
    }

    internal static void RecordFailed(string check) {
        if (Failed.Enabled) Failed.Add(1, new KeyValuePair<string, object?>(CheckTag, check));
    }
}
