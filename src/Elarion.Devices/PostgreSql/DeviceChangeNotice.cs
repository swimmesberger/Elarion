using System.Data.Common;
using Elarion.Abstractions.Identity;
using Elarion.Abstractions.Stores;
using Elarion.Coordination;
using Elarion.Sql;

namespace Elarion.Devices.PostgreSql;

/// <summary>
/// Has every node, once the transaction that changed a device is committed, ask again about what that device has open
/// (spec 0111, FR-030; <see cref="IOpenSignIns"/>), and the pages of people that it changed (<c>devices.changed</c>, spec 0120, FR-039).
/// </summary>
/// <remarks>
/// The notice names the device and says nothing else: what became of it is read from its row, so a notice too many costs one
/// read, a rollback to a savepoint drops none, and a commit that failed sends it as well: it may have reached the database. The
/// event says what became of the device, so it needs the commit, and such a rollback drops it.
/// </remarks>
internal class DeviceChangeNotice(DeviceChangeFeed feed, IServiceProvider services, IOpenSignIns? signIns = null) : ISqlSessionParticipant {
    private readonly HashSet<string> _changed = new(StringComparer.Ordinal);
    private readonly List<DeviceChange> _announced = [];

    // How many changes were announced when each savepoint was created, the oldest first.
    private readonly List<(string Name, int Mark)> _savepoints = [];
    private bool _enlisted;
    private bool _isCommitting;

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
        if (!feed.IsActive) return;
        var store = StoreScope.In(services).Key;
        foreach (var change in changes) feed.Changed(change with { Store = store });
    }

    /// <summary>Sends the notices now: the changes are committed.</summary>
    public void Send(IEnumerable<string> deviceIds) {
        foreach (var deviceId in deviceIds) Send(deviceId);
    }

    /// <summary>Sends one notice.</summary>
    protected virtual void Send(string deviceId) {
        signIns?.AskAgain(deviceId);
    }

    /// <inheritdoc />
    public void Join(DbTransaction transaction) {
        Clear();
    }

    /// <inheritdoc />
    public ValueTask FlushAsync(CancellationToken cancellationToken) {
        _isCommitting = true;
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask LeaveAsync(bool committed, CancellationToken cancellationToken) {
        if (committed || _isCommitting) Send(_changed);
        if (committed) Announce(_announced);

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
        _isCommitting = false;
    }
}

/// <summary>
/// The same for the configuration and the commands of a device, on the session of the store they are in: it wakes the link of
/// the device, on whichever node it is.
/// </summary>
internal sealed class DeviceOpenWorkNotice(DeviceChangeFeed feed, DeviceLinkWakes wakes, IServiceProvider services)
    : DeviceChangeNotice(feed, services) {
    /// <summary>Wakes the link of the device once the transaction of the session commits, or now without one.</summary>
    public void Wake(ISqlSession session, string deviceId) {
        if (session.CurrentTransaction is null) AmbientCommit.WakeNow((wakes, deviceId), static who => who.wakes.Wake(who.deviceId));
        else SendAfterCommit((ISqlSessionEnlistment)session, deviceId);
    }

    /// <summary>Tells the change once the transaction of the session commits, or now without one.</summary>
    public void Announce(ISqlSession session, DeviceChange change) {
        if (session.CurrentTransaction is null) Announce([change]);
        else AnnounceAfterCommit((ISqlSessionEnlistment)session, change);
    }

    /// <inheritdoc />
    protected override void Send(string deviceId) {
        wakes.Wake(deviceId);
    }
}
