using System.ComponentModel;
using Elarion.Abstractions;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Authorization;

namespace Elarion.Devices.Updates.Operations;

/// <summary>Lists the releases of device software.</summary>
public sealed record ListDeviceReleases : IQuery {
    /// <summary>One kind of device; every one when omitted.</summary>
    [Description("The kind of device; every one when omitted.")]
    public string? Kind { get; init; }
}

/// <summary>The releases, the highest number of each kind first.</summary>
public sealed record DeviceReleaseList {
    /// <summary>The releases.</summary>
    public required IReadOnlyList<DeviceRelease> Items { get; init; }
}

/// <summary>Lists the releases (<see cref="IDeviceReleases.ListAsync"/>).</summary>
[Operation(DeviceUpdatesModule.ListReleases, Transports = DeviceUpdatesModule.Transports)]
[RequirePermission(DeviceUpdatesModule.Releases, "list")]
[RequirePolicy(DeviceUpdatesModule.PeoplePolicy)]
[Description("Lists the releases of device software, the highest number of each kind first.")]
[ProducesError(DeviceUpdateErrorCodes.ApplicationWide, ErrorKind.Forbidden)]
internal sealed class ListDeviceReleasesHandler(IDeviceReleases releases) : IHandler<ListDeviceReleases, Result<DeviceReleaseList>> {
    /// <inheritdoc />
    public async ValueTask<Result<DeviceReleaseList>> HandleAsync(ListDeviceReleases query, CancellationToken ct) {
        var listed = await releases.ListAsync(query.Kind, ct).ConfigureAwait(false);
        return listed.IsSuccess ? new DeviceReleaseList { Items = listed.Value } : listed.Error;
    }
}

/// <summary>Adds a release: the three files a build made.</summary>
public sealed record AddDeviceRelease : ICommand {
    /// <summary>The text of the manifest, unchanged.</summary>
    [Description("The text of the manifest the build signed, unchanged.")]
    public required string Manifest { get; init; }

    /// <summary>The signature of the manifest.</summary>
    [Description("The signature of the manifest: ECDSA over P-256 with SHA-256 in DER, as base64.")]
    public required byte[] Signature { get; init; }

    /// <summary>The image, at most 8 MB.</summary>
    [Description("The image, at most 8 MB.")]
    public required ElarionFile Image { get; init; }
}

/// <summary>Adds a release (<see cref="IDeviceReleases.AddAsync"/>).</summary>
[Operation(DeviceUpdatesModule.AddRelease, Transports = OperationTransports.Rpc)]
[RequirePermission(DeviceUpdatesModule.Releases, "add")]
[RequirePolicy(DeviceUpdatesModule.PeoplePolicy)]
[Auditable(RequiresTrail = false)]
[Description("Adds a release of device software after its signature and image were checked. No device gets it before a rollout starts.")]
[ProducesError(DeviceUpdateErrorCodes.ReleaseInvalid, ErrorKind.Validation)]
[ProducesError(DeviceUpdateErrorCodes.SignatureInvalid, ErrorKind.Validation)]
[ProducesError(DeviceUpdateErrorCodes.ReleaseExists, ErrorKind.Conflict)]
[ProducesError(DeviceUpdateErrorCodes.ApplicationWide, ErrorKind.Forbidden)]
internal sealed class AddDeviceReleaseHandler(IDeviceReleases releases, IAuditScope audit)
    : IHandler<AddDeviceRelease, Result<DeviceRelease>> {
    /// <inheritdoc />
    public async ValueTask<Result<DeviceRelease>> HandleAsync(AddDeviceRelease command, CancellationToken ct) {
        var added = await releases.AddAsync(new DeviceReleaseUpload {
            Manifest = command.Manifest, Signature = command.Signature, Image = command.Image.Bytes
        }, ct).ConfigureAwait(false);
        if (added.IsSuccess) {
            audit.SetResourceId(added.Value.Id.ToString());
            audit.AddDetail("version", $"{added.Value.Kind} {added.Value.Version}");
        }

        return added;
    }
}

/// <summary>Deletes a release with its image and its rollouts.</summary>
public sealed record DeleteDeviceRelease : ICommand {
    /// <summary>The release's id.</summary>
    [Description("The release's id.")]
    public required Guid Id { get; init; }
}

/// <summary>What <c>deviceUpdates.releases.delete</c> answers.</summary>
public sealed record DeletedDeviceRelease {
    /// <summary>The release that is gone.</summary>
    public required Guid Id { get; init; }
}

/// <summary>Deletes a release (<see cref="IDeviceReleases.DeleteAsync"/>).</summary>
[Operation(DeviceUpdatesModule.DeleteRelease, Transports = DeviceUpdatesModule.Transports)]
[RequirePermission(DeviceUpdatesModule.Releases, "delete")]
[RequirePolicy(DeviceUpdatesModule.PeoplePolicy)]
[Auditable(RequiresTrail = false)]
[Writes("deviceUpdates.rollouts")]
[Description("Deletes a release with its image and its stopped rollouts. Refused while a rollout of it runs.")]
[ProducesError(DeviceUpdateErrorCodes.ReleaseNotFound, ErrorKind.NotFound)]
[ProducesError(DeviceUpdateErrorCodes.RolloutRunning, ErrorKind.Conflict)]
[ProducesError(DeviceUpdateErrorCodes.ApplicationWide, ErrorKind.Forbidden)]
internal sealed class DeleteDeviceReleaseHandler(IDeviceReleases releases, IAuditScope audit)
    : IHandler<DeleteDeviceRelease, Result<DeletedDeviceRelease>> {
    /// <inheritdoc />
    public async ValueTask<Result<DeletedDeviceRelease>> HandleAsync(DeleteDeviceRelease command, CancellationToken ct) {
        audit.SetResourceId(command.Id.ToString());
        var deleted = await releases.DeleteAsync(command.Id, ct).ConfigureAwait(false);
        return deleted.IsSuccess ? new DeletedDeviceRelease { Id = command.Id } : deleted.Error;
    }
}
