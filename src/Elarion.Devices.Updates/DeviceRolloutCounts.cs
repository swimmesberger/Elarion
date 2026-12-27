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
             SELECT o.id, u.updating, u.updated, u.failed, u.late, d.others, d.first_waiting, d.first_back
             FROM {DeviceRolloutRow.Table} o JOIN {DeviceReleaseRow.Table} r ON r.id = o.release_id
             CROSS JOIN LATERAL (
                 SELECT count(*) FILTER (WHERE state = 0 AND offered_at >= {late})::int AS updating,
                     count(*) FILTER (WHERE state = 1)::int AS updated,
                     count(*) FILTER (WHERE state = 2 OR (state = 0 AND offered_at < {late}))::int AS failed,
                     count(*) FILTER (WHERE state = 0 AND offered_at < {late})::int AS late
                 FROM {DeviceUpdateRow.Table} WHERE rollout_id = o.id) u
             CROSS JOIN LATERAL (
                 SELECT count(*) FILTER (WHERE (cardinality(r.models) = 0 OR s.hardware_model = ANY(r.models))
                         AND s.software_version IS DISTINCT FROM r.version)::int AS others,
                     0 AS first_waiting, 0 AS first_back
                 FROM elarion_devices v LEFT JOIN elarion_device_status s ON s.device_id = v.device_id
                 WHERE v.kind = o.kind AND v.state = 1) d
             """);
    }

    /// <summary>
    /// The same for whoever decides, at any report of any device: it looks at the devices of the rollout and at those named to be
    /// first, and not at every device of the kind. One that runs a higher release will not return with this one, so nobody waits.
    /// </summary>
    public static SqlStatement ForDecision(DateTimeOffset late) {
        return new SqlStatement(
            $"""
             SELECT o.id, u.updating, u.updated, u.failed, u.late, 0 AS others, d.first_waiting, d.first_back
             FROM {DeviceRolloutRow.Table} o JOIN {DeviceReleaseRow.Table} r ON r.id = o.release_id
             CROSS JOIN LATERAL (
                 SELECT count(*) FILTER (WHERE state = 0 AND offered_at >= {late})::int AS updating,
                     count(*) FILTER (WHERE state = 1)::int AS updated,
                     count(*) FILTER (WHERE state = 2 OR (state = 0 AND offered_at < {late}))::int AS failed,
                     count(*) FILTER (WHERE state = 0 AND offered_at < {late})::int AS late
                 FROM {DeviceUpdateRow.Table} WHERE rollout_id = o.id) u
             CROSS JOIN LATERAL (
                 SELECT count(*) FILTER (WHERE s.software_version IS DISTINCT FROM r.version
                         AND (runs.number IS NULL OR runs.number < r.number))::int AS first_waiting,
                     count(*) FILTER (WHERE s.software_version = r.version)::int AS first_back
                 FROM elarion_devices v LEFT JOIN elarion_device_status s ON s.device_id = v.device_id
                 LEFT JOIN {DeviceReleaseRow.Table} runs ON runs.kind = v.kind AND runs.version = s.software_version
                 WHERE v.device_id = ANY(o.first_devices) AND v.kind = o.kind AND v.state = 1) d
             """);
    }
}
