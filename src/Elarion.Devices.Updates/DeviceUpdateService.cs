using System.Globalization;
using System.Text;
using Elarion.Sql;

namespace Elarion.Devices.Updates;

/// <summary>
/// Decides per device, when it reports, what it is offered (ADR-0281). Whoever lets a device begin or ends an update holds the
/// lock on the row of the rollout, so its numbers are true on every node.
/// </summary>
internal sealed class DeviceUpdateService(
    ISqlCatalogSession session,
    IDeviceStore devices,
    DeviceUpdateOptions options,
    TimeProvider time) : IDeviceUpdates {
    /// <summary>How often a device may start with other software before its update has failed.</summary>
    internal const int MaxStarts = 3;

    internal const string NotBack = "It did not return with the release in time.";

    // What a slow network can add to a start computed from an uptime.
    private static readonly TimeSpan StartTolerance = TimeSpan.FromSeconds(10);

    /// <inheritdoc />
    public async ValueTask<DeviceUpdateOffer?> NextAsync(string deviceId, DeviceUpdateFailure? failure = null,
        CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrEmpty(deviceId);
        var device = await session.QueryFirstOrDefaultAsync<DeviceSoftwareRow>(
                $"""
                 SELECT d.device_id, d.tenant_id, d.kind, s.software_version, s.hardware_model, s.started_at, runs.number,
                     EXISTS (SELECT 1 FROM {DeviceRolloutRow.Table} o WHERE o.kind = d.kind AND o.state = 0) AS has_rollout,
                     EXISTS (SELECT 1 FROM {DeviceUpdateRow.Table} u
                         JOIN {DeviceRolloutRow.Table} o ON o.id = u.rollout_id JOIN {DeviceReleaseRow.Table} r ON r.id = o.release_id
                         WHERE u.device_id = d.device_id AND u.state <> 1 AND r.kind = d.kind
                         AND (r.number = runs.number OR (u.state = 0 AND r.number < runs.number))) AS has_update
                 FROM elarion_devices d JOIN elarion_device_status s ON s.device_id = d.device_id
                 LEFT JOIN {DeviceReleaseRow.Table} runs ON runs.kind = d.kind AND runs.version = s.software_version
                 WHERE d.device_id = {deviceId} AND d.state = 1
                 """,
                cancellationToken)
            .ConfigureAwait(false);
        // Almost every report of almost every device ends here, after one statement.
        if (device is null) return null;
        if (device.HasUpdate || failure is not null) await SettleAsync(device, failure, cancellationToken).ConfigureAwait(false);
        return device.HasRollout ? await OfferAsync(device, cancellationToken).ConfigureAwait(false) : null;
    }

    /// <inheritdoc />
    public async ValueTask<DeviceUpdateImage?> OpenImageAsync(string deviceId, Guid releaseId,
        CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrEmpty(deviceId);
        var release = await session.QueryFirstOrDefaultAsync<DeviceReleaseRow>(
                $"""
                 {DeviceReleaseRow.Select} WHERE id = {releaseId} AND {DeviceImageStream.IsOffered(releaseId, deviceId)}
                 """,
                cancellationToken)
            .ConfigureAwait(false);
        return release is null
            ? null
            : new DeviceUpdateImage { Content = new DeviceImageStream(session, release.Id, deviceId, release.Size), Sha256 = release.Sha256 };
    }

    // Ends the updates the device's report decides: it runs the release, or says why it does not.
    private async ValueTask SettleAsync(DeviceSoftwareRow device, DeviceUpdateFailure? failure,
        CancellationToken cancellationToken) {
        var now = DeviceTimes.Now(time);
        await using var work = await devices.BeginAsync(cancellationToken).ConfigureAwait(false);
        const short updated = (short)DeviceUpdateState.Updated;
        // Also of a rollout that stopped, and of an update that was given up: the device came late.
        var reached = await session.ExecuteAsync(
                $"""
                 UPDATE {DeviceUpdateRow.Table} u SET state = {updated}, ended_at = {now}, error = NULL
                 FROM {DeviceRolloutRow.Table} o JOIN {DeviceReleaseRow.Table} r ON r.id = o.release_id
                 WHERE u.device_id = {device.DeviceId} AND u.state <> {updated} AND o.id = u.rollout_id
                 AND r.kind = {device.Kind} AND r.version = {device.SoftwareVersion}
                 """,
                cancellationToken)
            .ConfigureAwait(false);
        if (reached > 0)
            await NoteAsync(work, device.DeviceId, device.TenantId, DeviceHistoryKinds.UpdateSucceeded, device.SoftwareVersion!, now,
                cancellationToken).ConfigureAwait(false);
        if (device.Number is { } number)
            await ForgetLowerAsync(device, number, cancellationToken).ConfigureAwait(false);
        if (failure is not null
            && await session.QueryFirstOrDefaultAsync<DeviceRolloutRow>(
                $"""
                 SELECT o.* FROM {DeviceRolloutRow.Table} o
                 JOIN {DeviceUpdateRow.Table} u ON u.rollout_id = o.id AND u.device_id = {device.DeviceId} AND u.state = 0
                 WHERE o.release_id = {failure.Id} ORDER BY o.created_at DESC LIMIT 1 FOR UPDATE OF o
                 """, cancellationToken).ConfigureAwait(false) is { } rollout) {
            await FailAsync(work, rollout, device.DeviceId, device.TenantId, Text(failure.Error, DeviceUpdateFailure.MaxErrorLength), now, cancellationToken).ConfigureAwait(false);
            await JudgeAsync(rollout, await CountAsync(rollout, cancellationToken).ConfigureAwait(false), now, cancellationToken)
                .ConfigureAwait(false);
        }

        await work.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<DeviceUpdateOffer?> OfferAsync(DeviceSoftwareRow device, CancellationToken cancellationToken) {
        // The newest that runs and fits; an older one is not looked at, or the device would update twice.
        var release = await session.QueryFirstOrDefaultAsync<DeviceReleaseRow>(
                $"""
                 SELECT r.id, r.kind, r.version, r.number, r.models, r.size, r.sha256, r.manifest, r.signature, r.created_at
                 FROM {DeviceRolloutRow.Table} o JOIN {DeviceReleaseRow.Table} r ON r.id = o.release_id
                 WHERE o.kind = {device.Kind} AND o.state = 0
                 AND (cardinality(r.models) = 0 OR {device.HardwareModel}::text = ANY(r.models))
                 ORDER BY o.created_at DESC, o.id DESC LIMIT 1
                 """,
                cancellationToken)
            .ConfigureAwait(false);
        if (release is null || release.Version == device.SoftwareVersion || release.Number < device.Number) return null;

        // Most of the devices wait for others most of the time. That is seen without the lock, which would let all of them wait for
        // each other, and is looked at again under it when the device may begin or something is to be noted.
        var now = DeviceTimes.Now(time);
        if (await session.QueryFirstOrDefaultAsync<DeviceRolloutRow>(
                $"{DeviceRolloutRow.Select} WHERE release_id = {release.Id} AND state = 0", cancellationToken).ConfigureAwait(false)
            is not { } seen) return null;
        var own = await session.FindAsync(DeviceUpdateRow.ByKey(seen.Id, device.DeviceId), cancellationToken).ConfigureAwait(false);
        if (own is null or { State: (short)DeviceUpdateState.Failed }) {
            var counts = await CountAsync(seen, cancellationToken).ConfigureAwait(false);
            if ((own is not null || !MayBegin(seen, counts, device.DeviceId, now)) && counts.Late == 0 && !IsOver(seen, counts)) return null;
        }

        await using var work = await devices.BeginAsync(cancellationToken).ConfigureAwait(false);
        var rollout = await session.QueryFirstOrDefaultAsync<DeviceRolloutRow>(
            $"{DeviceRolloutRow.Select} WHERE release_id = {release.Id} AND state = 0 FOR UPDATE", cancellationToken)
            .ConfigureAwait(false);
        var isOffered = rollout is not null
                        && await DecideAsync(work, rollout, release, device, now, cancellationToken).ConfigureAwait(false);
        await work.CommitAsync(cancellationToken).ConfigureAwait(false);
        return isOffered ? release.ToOffer() : null;
    }

    // Under the lock of the rollout.
    private async ValueTask<bool> DecideAsync(IDeviceWork work, DeviceRolloutRow rollout, DeviceReleaseRow release,
        DeviceSoftwareRow device, DateTimeOffset now, CancellationToken cancellationToken) {
        await GiveUpAsync(work, rollout, release, now, cancellationToken).ConfigureAwait(false);
        var update = await session.FindAsync(DeviceUpdateRow.ByKey(rollout.Id, device.DeviceId), cancellationToken)
            .ConfigureAwait(false);
        var goesOn = false;
        if (update is { State: (short)DeviceUpdateState.Updating }) {
            goesOn = true;
            if (device.StartedAt is { } started && (update.StartedAt is not { } before || started - before > StartTolerance)) {
                // The first start that is known is only noted when none was known before the offer.
                var starts = update.StartedAt is null ? update.Starts : update.Starts + 1;
                if (starts >= MaxStarts) {
                    goesOn = false;
                    await FailAsync(work, rollout, device.DeviceId, device.TenantId,
                        string.Create(CultureInfo.InvariantCulture, $"It started {starts} times with other software ({device.SoftwareVersion})."),
                        now, cancellationToken).ConfigureAwait(false);
                }
                else
                    await session.ExecuteAsync(
                            $"""
                             UPDATE {DeviceUpdateRow.Table} SET starts = {starts}, started_at = {started}
                             WHERE rollout_id = {rollout.Id} AND device_id = {device.DeviceId}
                             """,
                            cancellationToken)
                        .ConfigureAwait(false);
            }
        }
        else if (update is { State: (short)DeviceUpdateState.Updated })
            // It had returned with the release and runs something else again: the release did not last there.
            await FailAsync(work, rollout, device.DeviceId, device.TenantId,
                Text($"It went back to other software ({device.SoftwareVersion}).", DeviceUpdateFailure.MaxErrorLength), now,
                cancellationToken).ConfigureAwait(false);

        var counts = await CountAsync(rollout, cancellationToken).ConfigureAwait(false);
        if (await JudgeAsync(rollout, counts, now, cancellationToken).ConfigureAwait(false)) return false;
        // One that began goes on, also outside the window. One that failed waits until somebody resumes the rollout.
        if (goesOn) return true;
        if (update is not null || !MayBegin(rollout, counts, device.DeviceId, now)) return false;

        await ForgetLowerAsync(device, release.Number, cancellationToken).ConfigureAwait(false);
        await session.ExecuteAsync(
                $"""
                 INSERT INTO {DeviceUpdateRow.Table} (rollout_id, device_id, state, starts, started_at, offered_at)
                 VALUES ({rollout.Id}, {device.DeviceId}, 0, 0, {device.StartedAt}, {now})
                 """,
                cancellationToken)
            .ConfigureAwait(false);
        await NoteAsync(work, device.DeviceId, device.TenantId, DeviceHistoryKinds.UpdateOffered, release.Version, now,
            cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static bool MayBegin(DeviceRolloutRow rollout, DeviceRolloutCountsRow counts, string deviceId, DateTimeOffset now) {
        if (counts.Updating >= rollout.AtOnce || rollout.Window?.IsOpen(now) == false) return false;
        if (IsPastFirst(rollout, counts)) return true;
        return rollout.FirstDevices.Count > 0
            ? rollout.FirstDevices.Contains(deviceId)
            : counts.Updating + counts.Updated < rollout.FirstCount;
    }

    // Named devices that were blocked or retired are not waited for, but one of them must run the release.
    private static bool IsPastFirst(DeviceRolloutRow rollout, DeviceRolloutCountsRow counts) {
        return rollout.FirstDevices.Count > 0
            ? counts is { FirstWaiting: 0, FirstBack: > 0 }
            : counts.Updated >= rollout.FirstCount;
    }

    // Too many failed, or one of the first did.
    private static bool IsOver(DeviceRolloutRow rollout, DeviceRolloutCountsRow counts) {
        return counts.Failed > 0 && (counts.Failed >= rollout.StopAfter || !IsPastFirst(rollout, counts));
    }

    // An update to a lower release than the device runs or is offered now is over: it will not return with that one, and has not
    // failed either.
    private Task<int> ForgetLowerAsync(DeviceSoftwareRow device, long number, CancellationToken cancellationToken) {
        return session.ExecuteAsync(
            $"""
             DELETE FROM {DeviceUpdateRow.Table} u USING {DeviceRolloutRow.Table} o, {DeviceReleaseRow.Table} r
             WHERE u.device_id = {device.DeviceId} AND u.state = 0 AND o.id = u.rollout_id AND r.id = o.release_id
             AND r.kind = {device.Kind} AND r.number < {number}
             """,
            cancellationToken);
    }

    // Answers whether the rollout stopped.
    private async ValueTask<bool> JudgeAsync(DeviceRolloutRow rollout, DeviceRolloutCountsRow counts, DateTimeOffset now,
        CancellationToken cancellationToken) {
        if (!IsOver(rollout, counts)) return false;
        const short failed = (short)DeviceRolloutState.Failed;
        await session.ExecuteAsync(
            $"UPDATE {DeviceRolloutRow.Table} SET state = {failed}, changed_at = {now} WHERE id = {rollout.Id} AND state = 0",
            cancellationToken).ConfigureAwait(false);
        return true;
    }

    // The devices that are not back in time. Nothing waits for them: another device of the rollout asks.
    private async ValueTask GiveUpAsync(IDeviceWork work, DeviceRolloutRow rollout, DeviceReleaseRow release, DateTimeOffset now,
        CancellationToken cancellationToken) {
        const short failed = (short)DeviceUpdateState.Failed;
        var late = await session.QueryAsync<DeviceUpdateRow>(
                $"""
                 UPDATE {DeviceUpdateRow.Table} SET state = {failed}, ended_at = {now}, error = {NotBack}
                 WHERE rollout_id = {rollout.Id} AND state = 0 AND offered_at < {now - options.ReturnsWithin} RETURNING *
                 """,
                cancellationToken)
            .ConfigureAwait(false);
        foreach (var update in late)
            await NoteAsync(work, update.DeviceId, null, DeviceHistoryKinds.UpdateFailed, $"{release.Version}: {NotBack}", now,
                cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask FailAsync(IDeviceWork work, DeviceRolloutRow rollout, string deviceId, string? tenant, string error,
        DateTimeOffset now, CancellationToken cancellationToken) {
        const short failed = (short)DeviceUpdateState.Failed;
        await session.ExecuteAsync(
                $"""
                 UPDATE {DeviceUpdateRow.Table} SET state = {failed}, ended_at = {now}, error = {error}
                 WHERE rollout_id = {rollout.Id} AND device_id = {deviceId} AND state <> {failed}
                 """,
                cancellationToken)
            .ConfigureAwait(false);
        var release = await session.FindAsync(DeviceReleaseRow.ByKey(rollout.ReleaseId), cancellationToken).ConfigureAwait(false);
        await NoteAsync(work, deviceId, tenant, DeviceHistoryKinds.UpdateFailed, $"{release!.Version}: {error}", now, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async ValueTask NoteAsync(IDeviceWork work, string deviceId, string? tenant, string kind, string message,
        DateTimeOffset now, CancellationToken cancellationToken) {
        await work.AddHistoryAsync([
            new DeviceHistoryDraft {
                DeviceId = deviceId, Kind = kind, At = now,
                Message = Text(message, DeviceReportEntry.MaxMessageLength)
            }
        ], cancellationToken).ConfigureAwait(false);
        work.Announce(DeviceChange.OfWork(deviceId, tenant));
    }

    // As PostgreSQL can store it: without the null character, and cut between two characters.
    private static string Text(string text, int length) {
        var kept = new StringBuilder(Math.Min(text.Length, length));
        foreach (var rune in text.EnumerateRunes()) {
            if (kept.Length + rune.Utf16SequenceLength > length) break;
            if (rune.Value != 0) kept.Append(rune.ToString());
        }

        return kept.ToString();
    }

    private async ValueTask<DeviceRolloutCountsRow> CountAsync(DeviceRolloutRow rollout, CancellationToken cancellationToken) {
        return (await session.QueryFirstOrDefaultAsync<DeviceRolloutCountsRow>(
            $"{DeviceRolloutCounts.ForDecision(DeviceTimes.Now(time) - options.ReturnsWithin)} WHERE o.id = {rollout.Id}",
            cancellationToken).ConfigureAwait(false))!;
    }
}
