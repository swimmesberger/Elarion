using Elarion.Abstractions.Hosting;
using Elarion.Abstractions;
using Elarion.Abstractions.Results;

namespace Elarion.Devices.Updates;

/// <summary>
/// The releases of device software and their rollouts (spec 0131, ADR-0281). They are the whole application's, so on a host with
/// several stores they are in its own, and a caller in another one is refused with <see cref="DeviceUpdateErrorCodes.ApplicationWide"/>. A change is part of the caller's unit of work.
/// </summary>
/// <example>
/// <code>
/// var release = await releases.AddAsync(new DeviceReleaseUpload { Manifest = manifest, Signature = signature, Image = image }, ct);
/// await releases.StartAsync(release.Value.Id, new DeviceRolloutOptions { FirstDevices = [onMyDesk], AtOnce = 20 }, ct);
/// </code>
/// </example>
[UsesCapability(ElarionCapability.DeviceUpdates)]
public interface IDeviceReleases {
    /// <summary>Adds a release after its signature, size and digest were checked. No device is offered it yet.</summary>
    ValueTask<Result<DeviceRelease>> AddAsync(DeviceReleaseUpload upload, CancellationToken cancellationToken = default);

    /// <summary>The releases, the highest number of each kind first; of one kind when it is given.</summary>
    ValueTask<Result<IReadOnlyList<DeviceRelease>>> ListAsync(string? kind = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes a release with its image and its rollouts. One with a rollout that runs is refused with
    /// <see cref="DeviceUpdateErrorCodes.RolloutRunning"/>.
    /// </summary>
    ValueTask<Result<Unit>> DeleteAsync(Guid releaseId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Begins to offer a release. A device gets the newest rollout that runs and fits it, so an older one need not be stopped.
    /// </summary>
    ValueTask<Result<DeviceRollout>> StartAsync(Guid releaseId, DeviceRolloutOptions? options = null,
        CancellationToken cancellationToken = default);

    /// <summary>The rollouts, newest first, at most 100; of one kind when it is given.</summary>
    ValueTask<Result<IReadOnlyList<DeviceRollout>>> ListRolloutsAsync(string? kind = null,
        CancellationToken cancellationToken = default);

    /// <summary>The newest failures of a rollout, at most 100.</summary>
    ValueTask<Result<IReadOnlyList<FailedDeviceUpdate>>> ListFailuresAsync(Guid rolloutId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Stops a rollout: no device is offered the release or its image any longer. One that has the image may still install it.
    /// </summary>
    ValueTask<Result<DeviceRollout>> StopAsync(Guid rolloutId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Resumes a rollout that stopped. The devices that failed or did not return are offered the release again, and failures are
    /// counted from zero.
    /// </summary>
    ValueTask<Result<DeviceRollout>> ResumeAsync(Guid rolloutId, CancellationToken cancellationToken = default);
}
