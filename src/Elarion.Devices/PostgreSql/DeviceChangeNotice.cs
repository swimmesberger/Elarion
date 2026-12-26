using System.Data.Common;
using Elarion.Sql;

namespace Elarion.Devices.PostgreSql;

/// <summary>
/// Tells every node, once the transaction that changed a device is committed, to look at the connections of that device
/// (spec 0111, FR-030), and the pages of people that it changed (<c>devices.changed</c>, spec 0120, FR-039).
/// </summary>
/// <remarks>
/// The notice names the device and says nothing else: what became of it is read from its row, so a notice too many costs one
/// read, and a rollback to a savepoint drops none. The event says what became of the device, so such a rollback drops it.
/// </remarks>
internal class DeviceChangeNotice(DeviceChangeFeed feed, ISqlHints? hints = null) : ISqlSessionParticipant {
    /// <summary>The channel of the notices.</summary>
    public const string Channel = "elarion_devices";

    private readonly HashSet<string> _changed = new(StringComparer.Ordinal);
    private readonly List<DeviceChange> _announced = [];

    // How many changes were announced when each savepoint was created, the oldest first.
    private readonly List<(string Name, int Mark)> _savepoints = [];
    private bool _enlisted;

    /// <summary>Sends the notice when the transaction of <paramref name="session"/> commits.</summary>
    public void SendAfterCommit(ISqlSessionEnlistment session, string deviceId) {
        Enlist(session);
        _changed.Add(deviceId);
    }

    /// <summary>Hands the change to <c>devices.changed</c> when the transaction of <paramref name="session"/> commits.</summary>
    public void AnnounceAfterCommit(ISqlSessionEnlistment session, DeviceChange change) {
        if (!feed.IsActive) return;
        Enlist(session);
        _announced.Add(change);
    }

    /// <summary>Hands the changes to <c>devices.changed</c> now: they are committed.</summary>
    public void Announce(IEnumerable<DeviceChange> changes) {
        foreach (var change in changes) feed.Changed(change);
    }

    /// <summary>Sends the notices now: the changes are committed.</summary>
    public void Send(IEnumerable<string> deviceIds) {
        foreach (var deviceId in deviceIds) Send(deviceId);
    }

    /// <summary>Sends one notice.</summary>
    protected virtual void Send(string deviceId) {
        hints?.Send(Channel, deviceId);
    }

    /// <inheritdoc />
    public void Join(DbTransaction transaction) {
        Clear();
    }

    /// <inheritdoc />
    public ValueTask FlushAsync(CancellationToken cancellationToken) {
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask LeaveAsync(bool committed, CancellationToken cancellationToken) {
        if (committed) {
            Send(_changed);
            Announce(_announced);
        }

        Clear();
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask SavepointAsync(SqlSavepointAction action, string name, CancellationToken cancellationToken) {
        var index = _savepoints.FindLastIndex(savepoint => savepoint.Name == name);
        switch (action) {
            case SqlSavepointAction.Created:
                _savepoints.Add((name, _announced.Count));
                break;
            case SqlSavepointAction.RolledBackTo:
                // One created before this joined: everything announced is after it.
                var mark = index < 0 ? 0 : _savepoints[index].Mark;
                _announced.RemoveRange(mark, _announced.Count - mark);
                _savepoints.RemoveRange(index + 1, _savepoints.Count - index - 1);
                break;
            case SqlSavepointAction.Released:
                if (index >= 0) _savepoints.RemoveRange(index, _savepoints.Count - index);
                break;
        }

        return ValueTask.CompletedTask;
    }

    private void Enlist(ISqlSessionEnlistment session) {
        if (_enlisted) return;
        _enlisted = true;
        // It joins the open transaction at once, which empties what it holds: the change is added after.
        session.Enlist(this);
    }

    private void Clear() {
        _changed.Clear();
        _announced.Clear();
        _savepoints.Clear();
    }
}

/// <summary>
/// The same for the configuration and the commands of a device, on the session of the store they are in: it wakes the link of
/// the device, on whichever node it is.
/// </summary>
internal sealed class DeviceOpenWorkNotice(DeviceChangeFeed feed, DeviceLinkWakes wakes, ISqlHints? hints = null)
    : DeviceChangeNotice(feed, hints) {
    private readonly ISqlHints? _hints = hints;

    /// <inheritdoc />
    protected override void Send(string deviceId) {
        // A hint reaches this node as well.
        if (_hints is null) wakes.Wake(deviceId);
        else _hints.Send(DeviceLinks.Channel, DeviceLinks.WakeHint(deviceId));
    }
}
