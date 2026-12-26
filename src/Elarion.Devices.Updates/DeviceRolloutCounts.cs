using Elarion.Sql;

namespace Elarion.Devices.Updates;

/// <summary>The statement that counts the devices of rollouts, for the decision and for the page alike.</summary>
internal static class DeviceRolloutCounts {
    /// <summary>
    /// A row per rollout <c>o</c>; add a condition on it. A device that was offered the release before
    /// <paramref name="late"/> and is not back counts as failed, whether that was noted already or not.
    /// </summary>
    public static SqlStatement Of(DateTimeOffset late) {
        return new SqlStatement(
            $"""
             SELECT o.id, u.updating, u.updated, u.failed, d.others, d.first_waiting, d.first_back
             FROM {DeviceRolloutRow.Table} o JOIN {DeviceReleaseRow.Table} r ON r.id = o.release_id
             CROSS JOIN LATERAL (
                 SELECT count(*) FILTER (WHERE state = 0 AND offered_at >= {late})::int AS updating,
                     count(*) FILTER (WHERE state = 1)::int AS updated,
                     count(*) FILTER (WHERE state = 2 OR (state = 0 AND offered_at < {late}))::int AS failed
                 FROM {DeviceUpdateRow.Table} WHERE rollout_id = o.id) u
             CROSS JOIN LATERAL (
                 SELECT count(*) FILTER (WHERE (cardinality(r.models) = 0 OR s.hardware_model = ANY(r.models))
                         AND s.software_version IS DISTINCT FROM r.version)::int AS others,
                     count(*) FILTER (WHERE v.device_id = ANY(o.first_devices)
                         AND s.software_version IS DISTINCT FROM r.version)::int AS first_waiting,
                     count(*) FILTER (WHERE v.device_id = ANY(o.first_devices)
                         AND s.software_version = r.version)::int AS first_back
                 FROM elarion_devices v LEFT JOIN elarion_device_status s ON s.device_id = v.device_id
                 WHERE v.kind = o.kind AND v.state = 1) d
             """);
    }
}
