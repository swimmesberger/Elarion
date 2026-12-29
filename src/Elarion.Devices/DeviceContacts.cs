using System.Collections.Concurrent;
using Elarion.Abstractions.Coordination;

namespace Elarion.Devices;

/// <summary>
/// When this node last heard from which device, kept in memory so that a request pays nothing for it (ADR-0270);
/// <see cref="DevicePresenceService"/> writes it.
/// </summary>
/// <remarks>
/// Other nodes know a contact by what is written, so it is written every 25 seconds. A host that is one node asks this memory
/// instead and writes every few minutes (ADR-0322): what a new process has to know, and what a crash may lose.
/// </remarks>
internal sealed class DeviceContacts(TimeProvider time, INodeHints hints) {
    /// <summary>The oldest a written time may get while the device keeps in contact with one of several nodes.</summary>
    public static readonly TimeSpan Freshness = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan Forgotten = TimeSpan.FromHours(1);

    /// <summary>Whether this node is set up as the only one, so nobody else has to read what it hears.</summary>
    public bool IsOnlyNode => !hints.ReachesOtherNodes;

    private readonly ConcurrentDictionary<string, Times> _devices = new(StringComparer.Ordinal);

    /// <summary>Notes a contact now.</summary>
    public void Heard(string deviceId) {
        Heard(deviceId, time.GetUtcNow());
    }

    /// <summary>Notes a contact at <paramref name="at"/>, unless a later one is known.</summary>
    public void Heard(string deviceId, DateTimeOffset at) {
        at = AsStored(at);
        while (true) {
            var times = _devices.GetOrAdd(deviceId, static _ => new Times());
            lock (times) {
                // It was removed since it was read, and nobody would look at what is noted there.
                if (times.IsRemoved) continue;
                if (at <= times.Heard) return;

                // No device is marked after a shorter silence. A new entry was silent for ever.
                if (at - times.Heard > DeviceKinds.ShortestLimit) times.BackAt = at;
                if (at >= times.WatchedFrom) {
                    times.BackAt = at;
                    times.WatchedFrom = null;
                }

                times.Heard = at;
                return;
            }
        }
    }

    /// <summary>The time to answer for a device that this node heard, or <see langword="null"/> where what is written counts.</summary>
    public DateTimeOffset? LastHeard(string deviceId) {
        if (!IsOnlyNode || !_devices.TryGetValue(deviceId, out var times)) return null;

        lock (times) return times.Heard;
    }

    /// <summary>
    /// Contacts before <paramref name="from"/> do not say any more that the device is there, as after it was unblocked: the next one is
    /// written at once.
    /// </summary>
    public void WatchFrom(string deviceId, DateTimeOffset from) {
        if (!_devices.TryGetValue(deviceId, out var times)) return;

        lock (times) times.WatchedFrom = AsStored(from);
    }

    // Whole microseconds, as PostgreSQL stores it, so that what the memory answers is what a later read finds.
    private static DateTimeOffset AsStored(DateTimeOffset at) {
        return at.AddTicks(-(at.Ticks % TimeSpan.TicksPerMicrosecond));
    }

    /// <summary>
    /// The contacts to write: all that were not, or only those of devices that may be shown as offline: whose written time is older
    /// than <see cref="Freshness"/>, or, where this is the only node, that were silent for long or are heard for the first time.
    /// </summary>
    /// <param name="all">Whether to write every contact that is not written.</param>
    /// <param name="keptFor">How long a device is remembered that is not heard any more; an hour if that is longer.</param>
    public List<DeviceContact> Due(bool all, TimeSpan keptFor = default) {
        var due = new List<DeviceContact>();
        var now = time.GetUtcNow();
        var isOnlyNode = IsOnlyNode;
        if (keptFor < Forgotten) keptFor = Forgotten;
        foreach (var (deviceId, times) in _devices)
            lock (times) {
                if (times.Heard > times.Written) {
                    if (all || (isOnlyNode ? times.BackAt is not null : times.Heard - times.Written > Freshness))
                        due.Add(new DeviceContact(deviceId, times.Heard));
                }
                else if (all && now - times.Heard > keptFor) {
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
            if (contact.At >= times.BackAt) times.BackAt = null;
        }
    }

    private sealed class Times {
        public DateTimeOffset Heard;
        public DateTimeOffset Written;

        /// <summary>The first contact after a silence so long that the device may be marked offline; none once it is written.</summary>
        public DateTimeOffset? BackAt;

        public DateTimeOffset? WatchedFrom;
        public bool IsRemoved;
    }
}

/// <summary>A device was heard at a time.</summary>
internal readonly record struct DeviceContact(string DeviceId, DateTimeOffset At);
