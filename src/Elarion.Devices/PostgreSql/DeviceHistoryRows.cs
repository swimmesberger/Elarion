using Elarion.Sql;

namespace Elarion.Devices.PostgreSql;

/// <summary>Adds entries to the history of devices.</summary>
internal static class DeviceHistoryRows {
    /// <summary>
    /// Adds them in their order. A device's key says which of its entries are there already, so a second one with the same
    /// key is left out.
    /// </summary>
    public static async ValueTask AddAsync(ISqlStatementSession session, IReadOnlyCollection<DeviceHistoryDraft> entries,
        CancellationToken cancellationToken) {
        var devices = SqlArray.Of(entries.Select(static entry => entry.DeviceId));
        var sources = SqlArray.Of(entries.Select(static entry => (short)entry.Source));
        var kinds = SqlArray.Of(entries.Select(static entry => entry.Kind));
        var times = SqlArray.Of(entries.Select(static entry => entry.At));
        var deviceTimes = SqlArray.Of(entries.Select(static entry => entry.DeviceAt));
        var messages = SqlArray.Of(entries.Select(static entry => entry.Message));
        var data = SqlArray.Of(entries.Select(static entry => entry.Data));
        var keys = SqlArray.Of(entries.Select(static entry => entry.Key));
        await session.ExecuteAsync(
                $"""
                 INSERT INTO {DeviceHistoryRow.Table} (device_id, source, kind, at, device_at, message, data, entry_key)
                 SELECT e.device_id, e.source, e.kind, e.at, e.device_at, e.message, e.data::json, e.entry_key
                 FROM unnest({devices}, {sources}, {kinds}, {times}, {deviceTimes}, {messages}, {data}, {keys})
                     WITH ORDINALITY AS e (device_id, source, kind, at, device_at, message, data, entry_key, place)
                 ORDER BY e.place
                 ON CONFLICT (device_id, entry_key) WHERE entry_key IS NOT NULL DO NOTHING
                 """,
                cancellationToken)
            .ConfigureAwait(false);
    }
}
