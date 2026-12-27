using System.Collections.Concurrent;

namespace Elarion.Devices;

/// <summary>
/// When this node last heard from which device, kept in memory so that a request pays nothing for it (ADR-0270);
/// <see cref="DevicePresenceService"/> writes it.
/// </summary>
internal sealed class DeviceContacts(TimeProvider time) {
    /// <summary>The oldest a written time may get while the device keeps in contact.</summary>
    public static readonly TimeSpan Freshness = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan Forgotten = TimeSpan.FromHours(1);

    private readonly ConcurrentDictionary<string, Times> _devices = new(StringComparer.Ordinal);

    /// <summary>Notes a contact now.</summary>
    public void Heard(string deviceId) {
        Heard(deviceId, time.GetUtcNow());
    }

    /// <summary>Notes a contact at <paramref name="at"/>, unless a later one is known.</summary>
    public void Heard(string deviceId, DateTimeOffset at) {
        while (true) {
            var times = _devices.GetOrAdd(deviceId, static _ => new Times());
            lock (times) {
                // It was removed since it was read, and nobody would look at what is noted there.
                if (times.IsRemoved) continue;
                if (at > times.Heard) times.Heard = at;
                return;
            }
        }
    }

    /// <summary>
    /// The contacts to write: all that were not, or only those of devices whose written time is older than
    /// <see cref="Freshness"/>, which may be shown as offline.
    /// </summary>
    public List<DeviceContact> Due(bool all) {
        var due = new List<DeviceContact>();
        var now = time.GetUtcNow();
        foreach (var (deviceId, times) in _devices)
            lock (times) {
                if (times.Heard > times.Written) {
                    if (all || times.Heard - times.Written > Freshness) due.Add(new DeviceContact(deviceId, times.Heard));
                }
                else if (all && now - times.Heard > Forgotten) {
                    // One entry per device that is around, not per device there ever was.
                    times.IsRemoved = true;
                    _devices.TryRemove(deviceId, out _);
                }
            }

        return due;
    }

    /// <summary>Notes that a contact was written.</summary>
    public void Written(DeviceContact contact) {
        if (!_devices.TryGetValue(contact.DeviceId, out var times)) return;
        lock (times) {
            if (contact.At > times.Written) times.Written = contact.At;
        }
    }

    private sealed class Times {
        public DateTimeOffset Heard;
        public DateTimeOffset Written;
        public bool IsRemoved;
    }
}

/// <summary>A device was heard at a time.</summary>
internal readonly record struct DeviceContact(string DeviceId, DateTimeOffset At);
