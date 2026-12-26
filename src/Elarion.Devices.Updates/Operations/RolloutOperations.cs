using System.ComponentModel;
using Elarion.Abstractions;
using Elarion.Abstractions.Auditing;
using Elarion.Abstractions.Authorization;

namespace Elarion.Devices.Updates.Operations;

/// <summary>Lists the rollouts.</summary>
public sealed record ListDeviceRollouts : IQuery {
    /// <summary>One kind of device; every one when omitted.</summary>
    [Description("The kind of device; every one when omitted.")]
    public string? Kind { get; init; }
}

/// <summary>The rollouts, newest first.</summary>
public sealed record DeviceRolloutList {
    /// <summary>The rollouts, at most 100.</summary>
    public required IReadOnlyList<DeviceRollout> Items { get; init; }
}

/// <summary>Lists the rollouts (<see cref="IDeviceReleases.ListRolloutsAsync"/>).</summary>
[Operation(DeviceUpdatesModule.ListRollouts, Transports = DeviceUpdatesModule.Transports)]
[RequirePermission(DeviceUpdatesModule.Rollouts, "list")]
[RequirePolicy(DeviceUpdatesModule.PeoplePolicy)]
[Description("Lists the rollouts of device software, newest first, with how many devices are updating, updated and failed.")]
[ProducesError(DeviceUpdateErrorCodes.ApplicationWide, ErrorKind.Forbidden)]
internal sealed class ListDeviceRolloutsHandler(IDeviceReleases releases) : IHandler<ListDeviceRollouts, Result<DeviceRolloutList>> {
    /// <inheritdoc />
    public async ValueTask<Result<DeviceRolloutList>> HandleAsync(ListDeviceRollouts query, CancellationToken ct) {
        var listed = await releases.ListRolloutsAsync(query.Kind, ct).ConfigureAwait(false);
        return listed.IsSuccess ? new DeviceRolloutList { Items = listed.Value } : listed.Error;
    }
}

/// <summary>Lists the devices whose update failed.</summary>
public sealed record ListDeviceUpdateFailures : IQuery {
    /// <summary>The rollout's id.</summary>
    [Description("The rollout's id.")]
    public required Guid Id { get; init; }
}

/// <summary>The failures of a rollout, newest first.</summary>
public sealed record DeviceUpdateFailureList {
    /// <summary>The failures, at most 100.</summary>
    public required IReadOnlyList<FailedDeviceUpdate> Items { get; init; }
}

/// <summary>Lists the failures of a rollout (<see cref="IDeviceReleases.ListFailuresAsync"/>).</summary>
[Operation(DeviceUpdatesModule.ListFailures, Transports = DeviceUpdatesModule.Transports)]
[RequirePermission(DeviceUpdatesModule.Rollouts, "failures")]
[RequirePolicy(DeviceUpdatesModule.PeoplePolicy)]
[Description("Lists the devices whose update failed in a rollout, with the reason, newest first.")]
[ProducesError(DeviceUpdateErrorCodes.RolloutNotFound, ErrorKind.NotFound)]
[ProducesError(DeviceUpdateErrorCodes.ApplicationWide, ErrorKind.Forbidden)]
internal sealed class ListDeviceUpdateFailuresHandler(IDeviceReleases releases)
    : IHandler<ListDeviceUpdateFailures, Result<DeviceUpdateFailureList>> {
    /// <inheritdoc />
    public async ValueTask<Result<DeviceUpdateFailureList>> HandleAsync(ListDeviceUpdateFailures query, CancellationToken ct) {
        var listed = await releases.ListFailuresAsync(query.Id, ct).ConfigureAwait(false);
        return listed.IsSuccess ? new DeviceUpdateFailureList { Items = listed.Value } : listed.Error;
    }
}

/// <summary>Starts a rollout.</summary>
public sealed record StartDeviceRollout : ICommand {
    /// <summary>The release's id.</summary>
    [Description("The id of the release.")]
    public required Guid ReleaseId { get; init; }

    /// <summary>How the release goes to the devices: one device first and then ten at once, unless set.</summary>
    [Description("How the release goes to the devices: one device first and then ten at once, unless set.")]
    public DeviceRolloutOptions? Options { get; init; }
}

/// <summary>Starts a rollout (<see cref="IDeviceReleases.StartAsync"/>).</summary>
[Operation(DeviceUpdatesModule.StartRollout, Transports = DeviceUpdatesModule.Transports)]
[RequirePermission(DeviceUpdatesModule.Rollouts, "start")]
[RequirePolicy(DeviceUpdatesModule.PeoplePolicy)]
[Auditable(RequiresTrail = false)]
[Description("Begins to offer a release to the devices it fits: a few first, then a number at once, until too many fail.")]
[ProducesError(DeviceUpdateErrorCodes.ReleaseNotFound, ErrorKind.NotFound)]
[ProducesError(DeviceUpdateErrorCodes.RolloutInvalid, ErrorKind.Validation)]
[ProducesError(DeviceUpdateErrorCodes.RolloutRunning, ErrorKind.Conflict)]
[ProducesError(DeviceUpdateErrorCodes.ApplicationWide, ErrorKind.Forbidden)]
internal sealed class StartDeviceRolloutHandler(IDeviceReleases releases, IAuditScope audit)
    : IHandler<StartDeviceRollout, Result<DeviceRollout>> {
    /// <inheritdoc />
    public async ValueTask<Result<DeviceRollout>> HandleAsync(StartDeviceRollout command, CancellationToken ct) {
        return RolloutAudit.Note(audit, await releases.StartAsync(command.ReleaseId, command.Options, ct).ConfigureAwait(false));
    }
}

/// <summary>Stops a rollout.</summary>
public sealed record StopDeviceRollout : ICommand {
    /// <summary>The rollout's id.</summary>
    [Description("The rollout's id.")]
    public required Guid Id { get; init; }
}

/// <summary>Stops a rollout (<see cref="IDeviceReleases.StopAsync"/>).</summary>
[Operation(DeviceUpdatesModule.StopRollout, Transports = DeviceUpdatesModule.Transports)]
[RequirePermission(DeviceUpdatesModule.Rollouts, "stop")]
[RequirePolicy(DeviceUpdatesModule.PeoplePolicy)]
[Auditable(RequiresTrail = false)]
[Description("Stops a rollout: no device is offered the release any longer. A device that has the image may still install it.")]
[ProducesError(DeviceUpdateErrorCodes.RolloutNotFound, ErrorKind.NotFound)]
[ProducesError(DeviceUpdateErrorCodes.ApplicationWide, ErrorKind.Forbidden)]
internal sealed class StopDeviceRolloutHandler(IDeviceReleases releases, IAuditScope audit)
    : IHandler<StopDeviceRollout, Result<DeviceRollout>> {
    /// <inheritdoc />
    public async ValueTask<Result<DeviceRollout>> HandleAsync(StopDeviceRollout command, CancellationToken ct) {
        audit.SetResourceId(command.Id.ToString());
        return RolloutAudit.Note(audit, await releases.StopAsync(command.Id, ct).ConfigureAwait(false));
    }
}

/// <summary>Resumes a rollout that stopped.</summary>
public sealed record ResumeDeviceRollout : ICommand {
    /// <summary>The rollout's id.</summary>
    [Description("The rollout's id.")]
    public required Guid Id { get; init; }
}

/// <summary>Resumes a rollout (<see cref="IDeviceReleases.ResumeAsync"/>).</summary>
[Operation(DeviceUpdatesModule.ResumeRollout, Transports = DeviceUpdatesModule.Transports)]
[RequirePermission(DeviceUpdatesModule.Rollouts, "resume")]
[RequirePolicy(DeviceUpdatesModule.PeoplePolicy)]
[Auditable(RequiresTrail = false)]
[Description("Resumes a rollout that stopped. The devices that failed are offered the release again, and failures are counted from zero.")]
[ProducesError(DeviceUpdateErrorCodes.RolloutNotFound, ErrorKind.NotFound)]
[ProducesError(DeviceUpdateErrorCodes.RolloutRunning, ErrorKind.Conflict)]
[ProducesError(DeviceUpdateErrorCodes.ApplicationWide, ErrorKind.Forbidden)]
internal sealed class ResumeDeviceRolloutHandler(IDeviceReleases releases, IAuditScope audit)
    : IHandler<ResumeDeviceRollout, Result<DeviceRollout>> {
    /// <inheritdoc />
    public async ValueTask<Result<DeviceRollout>> HandleAsync(ResumeDeviceRollout command, CancellationToken ct) {
        audit.SetResourceId(command.Id.ToString());
        return RolloutAudit.Note(audit, await releases.ResumeAsync(command.Id, ct).ConfigureAwait(false));
    }
}

/// <summary>What the audit trail keeps of a rollout.</summary>
internal static class RolloutAudit {
    public static Result<DeviceRollout> Note(IAuditScope audit, Result<DeviceRollout> rollout) {
        if (!rollout.IsSuccess) return rollout;
        audit.SetResourceId(rollout.Value.Id.ToString());
        audit.AddDetail("version", $"{rollout.Value.Release.Kind} {rollout.Value.Release.Version}");
        return rollout;
    }
}
