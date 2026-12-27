using System.Text.Json.Serialization;

namespace Elarion.Devices.Updates;

/// <summary>What a build hands over: an image, what it says about it, and its signature.</summary>
public sealed record DeviceReleaseUpload {
    /// <summary>
    /// The manifest, the JSON text that was signed, unchanged: <c>format</c> (<c>elarion.device.release.v1</c>), <c>kind</c>,
    /// <c>version</c>, <c>number</c>, <c>models</c>, <c>size</c> and <c>sha256</c>.
    /// </summary>
    public required string Manifest { get; init; }

    /// <summary>The signature of the manifest, ECDSA over P-256 with SHA-256 in DER, as <c>openssl dgst -sign</c> writes it.</summary>
    public required ReadOnlyMemory<byte> Signature { get; init; }

    /// <summary>The image.</summary>
    public required ReadOnlyMemory<byte> Image { get; init; }
}

/// <summary>A release: software for one kind of device. It never changes.</summary>
public sealed record DeviceRelease {
    /// <summary>Its id.</summary>
    public required Guid Id { get; init; }

    /// <summary>The kind of device it is for.</summary>
    public required string Kind { get; init; }

    /// <summary>Its version, which a device reports once it runs it.</summary>
    public required string Version { get; init; }

    /// <summary>Its number. A device installs a higher number than its own, and never a lower one.</summary>
    public required long Number { get; init; }

    /// <summary>The hardware models it fits; every one when empty.</summary>
    public required IReadOnlyList<string> Models { get; init; }

    /// <summary>The size of its image in bytes.</summary>
    public required int Size { get; init; }

    /// <summary>The SHA-256 of its image, lower-case hexadecimal.</summary>
    public required string Sha256 { get; init; }

    /// <summary>When it was added.</summary>
    public required DateTimeOffset CreatedAt { get; init; }
}

/// <summary>How a release goes to the devices.</summary>
public sealed record DeviceRolloutOptions {
    /// <summary>The most devices that can be named in <see cref="FirstDevices"/>.</summary>
    public const int MaxFirstDevices = 100;

    /// <summary>
    /// How many devices get it before the others: 1 unless set, 0 for none. All of them must have returned with it before
    /// another one gets it, and one that fails stops the rollout. Not used when <see cref="FirstDevices"/> names some.
    /// </summary>
    public int First { get; init; } = 1;

    /// <summary>Which devices get it first, by id, such as the one on your desk.</summary>
    public IReadOnlyList<string> FirstDevices { get; init; } = [];

    /// <summary>How many devices update at the same time: 10 unless set.</summary>
    public int AtOnce { get; init; } = 10;

    /// <summary>How many failures stop the rollout: 3 unless set.</summary>
    public int StopAfter { get; init; } = 3;

    /// <summary>The time of day in which devices begin; any time unless set.</summary>
    public DeviceUpdateWindow? Window { get; init; }
}

/// <summary>A time of day in which devices begin an update. One that began goes on after it.</summary>
public sealed record DeviceUpdateWindow {
    /// <summary>When it opens.</summary>
    public required TimeOnly From { get; init; }

    /// <summary>When it closes; earlier than <see cref="From"/> for a window over midnight.</summary>
    public required TimeOnly To { get; init; }

    /// <summary>The time zone, by its IANA name, for example <c>Europe/Vienna</c>.</summary>
    public required string TimeZone { get; init; }

    internal bool IsOpen(DateTimeOffset now) {
        // Checked when the rollout began; a zone a node does not know keeps the window closed.
        return TimeZoneInfo.TryFindSystemTimeZoneById(TimeZone, out var zone)
               && TimeOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime).IsBetween(From, To);
    }
}

/// <summary>Whether a rollout offers its release. The numbers are stored.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DeviceRolloutState>))]
public enum DeviceRolloutState {
    /// <summary>Devices are offered the release, also one that is created tomorrow.</summary>
    Running = 0,

    /// <summary>An operator stopped it.</summary>
    Stopped = 1,

    /// <summary>It stopped by itself after failures.</summary>
    Failed = 2
}

/// <summary>A rollout: a release on its way to the devices.</summary>
public sealed record DeviceRollout {
    /// <summary>Its id.</summary>
    public required Guid Id { get; init; }

    /// <summary>The release.</summary>
    public required DeviceRelease Release { get; init; }

    /// <summary>Whether it offers the release.</summary>
    public required DeviceRolloutState State { get; init; }

    /// <summary>How it goes about it.</summary>
    public required DeviceRolloutOptions Options { get; init; }

    /// <summary>How far it is.</summary>
    public required DeviceRolloutProgress Progress { get; init; }

    /// <summary>When it was started.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>When it last began, stopped or was resumed.</summary>
    public required DateTimeOffset ChangedAt { get; init; }
}

/// <summary>How many devices a rollout has reached.</summary>
public sealed record DeviceRolloutProgress {
    /// <summary>Devices that were offered the release and are not back.</summary>
    public required int Updating { get; init; }

    /// <summary>Devices that returned with it.</summary>
    public required int Updated { get; init; }

    /// <summary>Devices that failed since the rollout began or was last resumed.</summary>
    public required int Failed { get; init; }

    /// <summary>
    /// Active devices the release fits that run other software, with those that are updating and that failed. A device that runs a
    /// newer release counts too.
    /// </summary>
    public required int Others { get; init; }
}

/// <summary>A device whose update failed.</summary>
public sealed record FailedDeviceUpdate {
    /// <summary>The device.</summary>
    public required string DeviceId { get; init; }

    /// <summary>The device's name.</summary>
    public required string DeviceName { get; init; }

    /// <summary>What went wrong.</summary>
    public required string Error { get; init; }

    /// <summary>When it was noticed.</summary>
    public required DateTimeOffset At { get; init; }
}
