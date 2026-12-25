using System.Data.Common;
using Elarion.Sql;

namespace Elarion.Devices.PostgreSql;

/// <summary>
/// Tells every node, once the transaction that changed a device is committed, to look at the connections of that device
/// (spec 0111, FR-030). It names the device and says nothing else: what became of it is read from its row, so a notice
/// too many costs one read.
/// </summary>
/// <remarks>
/// That is also why a rollback to a savepoint drops nothing here: the notice is sent when the transaction commits, and the
/// row says that nothing happened.
/// </remarks>
internal sealed class DeviceChangeNotice(ISqlHints? hints = null) : ISqlSessionParticipant {
    /// <summary>The channel of the notices.</summary>
    public const string Channel = "elarion_devices";

    private readonly HashSet<string> _changed = new(StringComparer.Ordinal);
    private bool _enlisted;

    /// <summary>Sends the notice when the transaction of <paramref name="session"/> commits.</summary>
    public void SendAfterCommit(ISqlSessionEnlistment session, string deviceId) {
        if (!_enlisted) {
            _enlisted = true;
            // It joins the open transaction at once, which empties the set: the device is added after.
            session.Enlist(this);
        }

        _changed.Add(deviceId);
    }

    /// <summary>Sends the notices now: the changes are committed.</summary>
    public void Send(IEnumerable<string> deviceIds) {
        if (hints is null) return;
        foreach (var deviceId in deviceIds) hints.Send(Channel, deviceId);
    }

    /// <inheritdoc />
    public void Join(DbTransaction transaction) {
        _changed.Clear();
    }

    /// <inheritdoc />
    public ValueTask FlushAsync(CancellationToken cancellationToken) {
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask LeaveAsync(bool committed, CancellationToken cancellationToken) {
        if (committed) Send(_changed);
        _changed.Clear();
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask SavepointAsync(SqlSavepointAction action, string name, CancellationToken cancellationToken) {
        return ValueTask.CompletedTask;
    }
}
