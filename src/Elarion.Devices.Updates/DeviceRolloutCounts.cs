using Elarion.Sql;

namespace Elarion.Devices.Updates;

/// <summary>The statement that counts the devices of rollouts, for the decision and for the page alike.</summary>
internal static class DeviceRolloutCounts {
    /// <summary>
    /// A row per rollout <c>o</c>; add a condition on it. A device that was offered the release before
    /// <paramref name="late"/> and is not back counts as failed, whether that was noted already or not.
    /// </summary>
    /// <param name="late">The time.</param>
    /// <param name="first">
    /// Of the devices the rollout names to be first, those that are active, with what they run: they are in the stores of the devices, and
    /// the rollout is not. One that runs a higher release will not return with this one, so nobody waits for it.
    /// </param>
    public static SqlStatement Of(DateTimeOffset late, IReadOnlyCollection<DeviceSoftwareRow> first) {
        return new SqlStatement(
            $"""
             SELECT o.id, u.updating, u.updated, u.failed, u.late, d.first_waiting, d.first_back
             FROM {DeviceRolloutRow.Table} o JOIN {DeviceReleaseRow.Table} r ON r.id = o.release_id
             CROSS JOIN LATERAL (
                 SELECT count(*) FILTER (WHERE state = 0 AND offered_at >= {late})::int AS updating,
                     count(*) FILTER (WHERE state = 1)::int AS updated,
                     count(*) FILTER (WHERE state = 2 OR (state = 0 AND offered_at < {late}))::int AS failed,
                     count(*) FILTER (WHERE state = 0 AND offered_at < {late})::int AS late
                 FROM {DeviceUpdateRow.Table} WHERE rollout_id = o.id) u
             CROSS JOIN LATERAL (
                 SELECT count(*) FILTER (WHERE v.version <> r.version
                         AND (runs.number IS NULL OR runs.number < r.number))::int AS first_waiting,
                     count(*) FILTER (WHERE v.version = r.version)::int AS first_back
                 FROM unnest({SqlArray.Of(first.Select(static device => device.SoftwareVersion ?? ""))}) AS v (version)
                 LEFT JOIN {DeviceReleaseRow.Table} runs ON runs.kind = o.kind AND runs.version = v.version) d
             """);
    }
}
