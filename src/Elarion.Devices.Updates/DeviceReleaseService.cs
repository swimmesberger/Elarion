using Elarion.Abstractions;
using Elarion.Abstractions.Results;
using Elarion.Abstractions.Pipeline;
using Elarion.AmbientTenant;
using Elarion.ClientCommands;
using Elarion.DeviceReleases;
using Elarion.Sql;

namespace Elarion.Devices.Updates;

/// <summary>The rules of <see cref="IDeviceReleases"/>, on the catalog session, where the devices are.</summary>
internal sealed class DeviceReleaseService(
    ISqlOwnStoreSession session,
    DeviceKinds kinds,
    DeviceUpdateOptions options,
    TimeProvider time,
    IServiceProvider services) : IDeviceReleases {
    private const int MostRollouts = 100;
    private const int MostFailures = 100;
    private const int MostAtOnce = 10_000;

    /// <inheritdoc />
    public async ValueTask<Result<DeviceRelease>> AddAsync(DeviceReleaseUpload upload,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(upload);
        if (IsInTenant()) return DeviceUpdateErrors.ApplicationWide;
        if (upload.Image.Length > DeviceUpdateOptions.MaxImageBytes)
            return DeviceUpdateErrors.ReleaseInvalid($"An image has at most {DeviceUpdateOptions.MaxImageBytes / 1024 / 1024} MB.");
        // The signature first: what nobody signed is not read.
        if (upload.Manifest.Length > DeviceReleaseManifest.MaxLength
            || !DeviceReleaseKeys.Verify(options.PublicKeys, upload.Manifest, upload.Signature.Span))
            return DeviceUpdateErrors.SignatureInvalid;
        var (manifest, problem) = DeviceReleaseManifest.Read(upload.Manifest);
        if (manifest is null) return DeviceUpdateErrors.ReleaseInvalid(problem!);
        if (!manifest.Describes(upload.Image.Span))
            return DeviceUpdateErrors.ReleaseInvalid("The image is not the one the manifest names: its size or its digest differs.");
        if (kinds.Find(manifest.Kind) is null)
            return DeviceUpdateErrors.ReleaseInvalid($"The application declares no device kind '{manifest.Kind}'.");

        var release = new DeviceReleaseRow {
            Id = Guid.CreateVersion7(), Kind = manifest.Kind, Version = manifest.Version, Number = manifest.Number,
            Models = manifest.Models, Size = manifest.Size, Sha256 = manifest.Sha256, Manifest = upload.Manifest,
            Signature = upload.Signature.ToArray(), CreatedAt = CommandTimes.Now(time)
        };
        var added = await session.ExecuteAsync(
                $"""
                 INSERT INTO {DeviceReleaseRow.Table}
                     (id, kind, version, number, models, size, sha256, manifest, signature, image, created_at)
                 VALUES ({release.Id}, {release.Kind}, {release.Version}, {release.Number}, {SqlArray.Of(release.Models)},
                     {release.Size}, {release.Sha256}, {release.Manifest}, {release.Signature}, {upload.Image.ToArray()},
                     {release.CreatedAt})
                 ON CONFLICT DO NOTHING
                 """,
                cancellationToken)
            .ConfigureAwait(false);
        return added == 0 ? DeviceUpdateErrors.ReleaseExists : release.ToRelease();
    }

    /// <inheritdoc />
    public async ValueTask<Result<IReadOnlyList<DeviceRelease>>> ListAsync(string? kind = null,
        CancellationToken cancellationToken = default) {
        if (IsInTenant()) return DeviceUpdateErrors.ApplicationWide;
        var where = new SqlWhere();
        if (kind is not null) where.And($"kind = {kind}");
        var rows = await session.QueryAsync<DeviceReleaseRow>(
            $"{DeviceReleaseRow.Select} {where} ORDER BY kind, number DESC", cancellationToken).ConfigureAwait(false);
        return Result<IReadOnlyList<DeviceRelease>>.Success(rows.Select(static row => row.ToRelease()).ToArray());
    }

    /// <inheritdoc />
    public async ValueTask<Result<Unit>> DeleteAsync(Guid releaseId, CancellationToken cancellationToken = default) {
        if (IsInTenant()) return DeviceUpdateErrors.ApplicationWide;
        await using var own = await BeginAsync(cancellationToken).ConfigureAwait(false);
        if (!await LockReleaseAsync(releaseId, cancellationToken).ConfigureAwait(false)) return DeviceUpdateErrors.ReleaseNotFound;
        var deleted = await session.ExecuteAsync(
                $"""
                 DELETE FROM {DeviceReleaseRow.Table} WHERE id = {releaseId}
                 AND NOT EXISTS (SELECT 1 FROM {DeviceRolloutRow.Table} WHERE release_id = {releaseId} AND state = 0)
                 """,
                cancellationToken)
            .ConfigureAwait(false);
        if (deleted == 0) return DeviceUpdateErrors.RolloutRunning;
        if (own is not null) await own.CommitAsync(cancellationToken).ConfigureAwait(false);
        return Unit.Value;
    }

    /// <inheritdoc />
    public async ValueTask<Result<DeviceRollout>> StartAsync(Guid releaseId, DeviceRolloutOptions? options = null,
        CancellationToken cancellationToken = default) {
        if (IsInTenant()) return DeviceUpdateErrors.ApplicationWide;
        options ??= new DeviceRolloutOptions();
        if (ProblemOf(options) is { } problem) return DeviceUpdateErrors.RolloutInvalid(problem);
        await using var own = await BeginAsync(cancellationToken).ConfigureAwait(false);
        if (!await LockReleaseAsync(releaseId, cancellationToken).ConfigureAwait(false)
            || await session.FindAsync(DeviceReleaseRow.ByKey(releaseId), cancellationToken).ConfigureAwait(false) is not { } release)
            return DeviceUpdateErrors.ReleaseNotFound;

        var first = options.FirstDevices.Distinct(StringComparer.Ordinal).ToArray();
        if (first.Length > 0) {
            var known = await session.QueryAsync<DeviceIdRow>(
                    $"""
                     SELECT d.device_id
                     FROM elarion_devices d LEFT JOIN elarion_device_status s ON s.device_id = d.device_id
                     WHERE d.device_id = ANY({SqlArray.Of(first)}) AND d.kind = {release.Kind} AND d.state = 1
                     AND (cardinality({SqlArray.Of(release.Models)}) = 0 OR s.hardware_model = ANY({SqlArray.Of(release.Models)}))
                     AND NOT EXISTS (SELECT 1 FROM {DeviceReleaseRow.Table} r
                         WHERE r.kind = d.kind AND r.version = s.software_version AND r.number > {release.Number})
                     """,
                    cancellationToken)
                .ConfigureAwait(false);
            if (first.Except(known.Select(static device => device.DeviceId), StringComparer.Ordinal).FirstOrDefault() is { } stranger)
                return DeviceUpdateErrors.RolloutInvalid(
                    $"Device '{stranger}' cannot be first: it is no active device of the kind '{release.Kind}' with hardware the release fits, or it runs a higher release.");
        }

        var now = CommandTimes.Now(time);
        var row = new DeviceRolloutRow {
            Id = Guid.CreateVersion7(), ReleaseId = releaseId, Kind = release.Kind, State = (short)DeviceRolloutState.Running,
            FirstCount = first.Length > 0 ? first.Length : options.First, FirstDevices = first, AtOnce = options.AtOnce,
            StopAfter = options.StopAfter, WindowFrom = Minute(options.Window?.From), WindowTo = Minute(options.Window?.To),
            TimeZone = options.Window?.TimeZone, CreatedAt = now, ChangedAt = now
        };
        // Names the index: a conflict on anything else is a bug and not a rollout that runs.
        var started = await session.ExecuteAsync(
                $"""
                 INSERT INTO {DeviceRolloutRow.Table} (id, release_id, kind, state, first_count, first_devices, at_once,
                     stop_after, window_from, window_to, time_zone, created_at, changed_at)
                 VALUES ({row.Id}, {row.ReleaseId}, {row.Kind}, {row.State}, {row.FirstCount}, {SqlArray.Of(first)}, {row.AtOnce},
                     {row.StopAfter}, {row.WindowFrom}, {row.WindowTo}, {row.TimeZone}, {row.CreatedAt}, {row.ChangedAt})
                 ON CONFLICT (release_id) WHERE state = 0 DO NOTHING
                 """,
                cancellationToken)
            .ConfigureAwait(false);
        if (started == 0) return DeviceUpdateErrors.RolloutRunning;
        var answer = await ReadAsync(row.Id, cancellationToken).ConfigureAwait(false);
        if (own is not null) await own.CommitAsync(cancellationToken).ConfigureAwait(false);
        return answer;
    }

    /// <inheritdoc />
    public async ValueTask<Result<IReadOnlyList<DeviceRollout>>> ListRolloutsAsync(string? kind = null,
        CancellationToken cancellationToken = default) {
        if (IsInTenant()) return DeviceUpdateErrors.ApplicationWide;
        var where = new SqlWhere();
        if (kind is not null) where.And($"kind = {kind}");
        var rows = await session.QueryAsync<DeviceRolloutRow>(
            $"{DeviceRolloutRow.Select} {where} ORDER BY created_at DESC, id DESC LIMIT {MostRollouts}", cancellationToken)
            .ConfigureAwait(false);
        return Result<IReadOnlyList<DeviceRollout>>.Success(await CompleteAsync(rows, cancellationToken).ConfigureAwait(false));
    }

    /// <inheritdoc />
    public async ValueTask<Result<IReadOnlyList<FailedDeviceUpdate>>> ListFailuresAsync(Guid rolloutId,
        CancellationToken cancellationToken = default) {
        if (IsInTenant()) return DeviceUpdateErrors.ApplicationWide;
        if (await session.FindAsync(DeviceRolloutRow.ByKey(rolloutId), cancellationToken).ConfigureAwait(false) is null)
            return DeviceUpdateErrors.RolloutNotFound;
        var late = CommandTimes.Now(time) - options.ReturnsWithin;
        var rows = await session.QueryAsync<FailedDeviceUpdateRow>(
                $"""
                 SELECT u.device_id, COALESCE(d.name, u.device_id) AS device_name, u.offered_at, u.ended_at, u.error
                 FROM {DeviceUpdateRow.Table} u LEFT JOIN elarion_devices d ON d.device_id = u.device_id
                 WHERE u.rollout_id = {rolloutId} AND (u.state = 2 OR (u.state = 0 AND u.offered_at < {late}))
                 ORDER BY COALESCE(u.ended_at, u.offered_at) DESC, u.device_id LIMIT {MostFailures}
                 """,
                cancellationToken)
            .ConfigureAwait(false);
        return Result<IReadOnlyList<FailedDeviceUpdate>>.Success(rows.Select(row => new FailedDeviceUpdate {
            DeviceId = row.DeviceId, DeviceName = row.DeviceName, Error = row.Error ?? DeviceUpdateService.NotBack,
            At = row.EndedAt ?? row.OfferedAt + options.ReturnsWithin
        }).ToArray());
    }

    /// <inheritdoc />
    public async ValueTask<Result<DeviceRollout>> StopAsync(Guid rolloutId, CancellationToken cancellationToken = default) {
        if (IsInTenant()) return DeviceUpdateErrors.ApplicationWide;
        const short stopped = (short)DeviceRolloutState.Stopped;
        await session.ExecuteAsync(
                $"""
                 UPDATE {DeviceRolloutRow.Table} SET state = {stopped}, changed_at = {CommandTimes.Now(time)}
                 WHERE id = {rolloutId} AND state = 0
                 """,
                cancellationToken)
            .ConfigureAwait(false);
        return await ReadAsync(rolloutId, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<Result<DeviceRollout>> ResumeAsync(Guid rolloutId, CancellationToken cancellationToken = default) {
        if (IsInTenant()) return DeviceUpdateErrors.ApplicationWide;
        await using var own = await BeginAsync(cancellationToken).ConfigureAwait(false);
        // The release first, as whoever starts or deletes it.
        if (await session.FindAsync(DeviceRolloutRow.ByKey(rolloutId), cancellationToken).ConfigureAwait(false) is not { } found
            || !await LockReleaseAsync(found.ReleaseId, cancellationToken).ConfigureAwait(false)) return DeviceUpdateErrors.RolloutNotFound;
        var rollout = await session.QueryFirstOrDefaultAsync<DeviceRolloutRow>(
            $"{DeviceRolloutRow.Select} WHERE id = {rolloutId} FOR UPDATE", cancellationToken).ConfigureAwait(false);
        if (rollout is null) return DeviceUpdateErrors.RolloutNotFound;
        if (rollout.State != (short)DeviceRolloutState.Running) {
            // Another rollout of the release may have begun since.
            var resumed = await session.ExecuteAsync(
                    $"""
                     UPDATE {DeviceRolloutRow.Table} SET state = 0, changed_at = {CommandTimes.Now(time)} WHERE id = {rolloutId}
                     AND NOT EXISTS (
                         SELECT 1 FROM {DeviceRolloutRow.Table} WHERE release_id = {rollout.ReleaseId} AND state = 0)
                     """,
                    cancellationToken)
                .ConfigureAwait(false);
            if (resumed == 0) return DeviceUpdateErrors.RolloutRunning;
            // Those that failed begin anew. Those that returned stay counted, and those that are installing hold their places.
            await session.ExecuteAsync(
                    $"""
                     DELETE FROM {DeviceUpdateRow.Table} WHERE rollout_id = {rolloutId}
                     AND (state = 2 OR (state = 0 AND offered_at < {CommandTimes.Now(time) - options.ReturnsWithin}))
                     """,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        var answer = await ReadAsync(rolloutId, cancellationToken).ConfigureAwait(false);
        if (own is not null) await own.CommitAsync(cancellationToken).ConfigureAwait(false);
        return answer;
    }

    private async ValueTask<IUnitOfWorkScope?> BeginAsync(CancellationToken cancellationToken) {
        return session.CurrentTransaction is null
            ? await ((IUnitOfWork)session).BeginAsync(UnitOfWorkOptions.Default, cancellationToken).ConfigureAwait(false)
            : null;
    }

    // Whoever starts, resumes or deletes holds it, so a release is not deleted under a rollout that begins.
    private async ValueTask<bool> LockReleaseAsync(Guid id, CancellationToken cancellationToken) {
        return await session.QueryFirstOrDefaultAsync<DeviceReleaseIdRow>(
            $"SELECT id FROM {DeviceReleaseRow.Table} WHERE id = {id} FOR UPDATE", cancellationToken).ConfigureAwait(false) is not null;
    }

    private async ValueTask<Result<DeviceRollout>> ReadAsync(Guid rolloutId, CancellationToken cancellationToken) {
        return await session.FindAsync(DeviceRolloutRow.ByKey(rolloutId), cancellationToken).ConfigureAwait(false) is { } row
            ? (await CompleteAsync([row], cancellationToken).ConfigureAwait(false))[0]
            : DeviceUpdateErrors.RolloutNotFound;
    }

    private async ValueTask<IReadOnlyList<DeviceRollout>> CompleteAsync(IReadOnlyList<DeviceRolloutRow> rows,
        CancellationToken cancellationToken) {
        if (rows.Count == 0) return [];
        var releases = (await session.QueryAsync<DeviceReleaseRow>(
            $"{DeviceReleaseRow.Select} WHERE id = ANY({SqlArray.Of(rows.Select(static row => row.ReleaseId))})", cancellationToken)
            .ConfigureAwait(false)).ToDictionary(static release => release.Id);
        var counts = (await session.QueryAsync<DeviceRolloutCountsRow>(
            $"{DeviceRolloutCounts.Of(CommandTimes.Now(time) - options.ReturnsWithin)} WHERE o.id = ANY({SqlArray.Of(rows.Select(static row => row.Id))})",
            cancellationToken).ConfigureAwait(false)).ToDictionary(static count => count.Id);
        // Deleted between two statements, a rollout is left out.
        return rows.Where(row => releases.ContainsKey(row.ReleaseId) && counts.ContainsKey(row.Id)).Select(row => {
            var count = counts[row.Id];
            return row.ToRollout(releases[row.ReleaseId].ToRelease(), new DeviceRolloutProgress {
                Updating = count.Updating, Updated = count.Updated, Failed = count.Failed, Others = count.Others
            });
        }).ToArray();
    }

    private static string? ProblemOf(DeviceRolloutOptions options) {
        if (options.First is < 0 or > MostAtOnce) return $"First is 0 to {MostAtOnce} devices.";
        if (options.FirstDevices.Count > DeviceRolloutOptions.MaxFirstDevices)
            return $"At most {DeviceRolloutOptions.MaxFirstDevices} devices can be named to be first.";
        if (options.AtOnce is < 1 or > MostAtOnce) return $"AtOnce is 1 to {MostAtOnce} devices.";
        if (options.StopAfter is < 1 or > MostAtOnce) return $"StopAfter is 1 to {MostAtOnce} failures.";
        if (options.Window is not { } window) return null;
        if (Minute(window.From) == Minute(window.To)) return "The window opens and closes at the same minute, so it is never open.";
        return window.TimeZone.Length <= 64 && TimeZoneInfo.TryFindSystemTimeZoneById(window.TimeZone, out _)
            ? null
            : $"There is no time zone '{window.TimeZone}'. Name it as IANA does, for example Europe/Vienna.";
    }

    private static short? Minute(TimeOnly? at) {
        return at is { } time ? (short)(time.Hour * 60 + time.Minute) : null;
    }

    private bool IsInTenant() {
        return TenantLabel.Read(services) is not null;
    }
}
