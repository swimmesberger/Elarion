using Elarion.Abstractions;
using Elarion.Abstractions.DurableObjects;

namespace EdgeTelemetry.Api.Modules.Telemetry.Objects;

/// <summary>When a device was last heard from, and whether it has gone silent since.</summary>
/// <param name="LastReadingAt">The time of the device's latest reading.</param>
/// <param name="Silent">Whether no reading came for <see cref="DeviceSilence.Window"/> after it.</param>
public sealed record DeviceHeartbeat(DateTimeOffset LastReadingAt, bool Silent);

/// <summary>
/// A durable object per device (spec 0074): ingest tells it each batch's latest reading, and its alarm marks the device
/// silent when no newer reading came within <see cref="Window"/>. The build writes <c>IDeviceSilence</c>, its handle and
/// its descriptor; the calls of one device run one at a time on every node, as transactions of its state, so two
/// batches of one device never race on the heartbeat. It is also the NativeAOT tier's proof that an object with an alarm
/// publishes without a trim or AOT warning.
/// </summary>
[DurableObject("telemetry.silence")]
public sealed class DeviceSilence(IDurableObjectContext<string, DeviceHeartbeat> self) : IDurableAlarm {
    /// <summary>How long a device may stay quiet before it counts as silent.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Records a reading of <paramref name="at"/>, and moves the alarm to <see cref="Window"/> after it. A resent or late
    /// batch older than the latest reading changes nothing.
    /// </summary>
    public ValueTask<Result> HeardAsync(DateTimeOffset at, CancellationToken ct) {
        if (self.State is { } known && known.LastReadingAt >= at) return new(Result.Success());

        self.State = new DeviceHeartbeat(at, Silent: false);
        self.SetAlarm(at + Window);
        return new(Result.Success());
    }

    /// <summary>The device's heartbeat, or nothing for a device never heard from; waits for no other call.</summary>
    [ReadsOnly]
    public ValueTask<Result<DeviceHeartbeat?>> HeartbeatAsync(CancellationToken ct) {
        return new(self.State);
    }

    /// <summary>No reading came within the window: the device is silent until the next one.</summary>
    public ValueTask<Result> OnAlarmAsync(CancellationToken ct) {
        if (self.State is { } heard) self.State = heard with { Silent = true };
        return new(Result.Success());
    }
}
