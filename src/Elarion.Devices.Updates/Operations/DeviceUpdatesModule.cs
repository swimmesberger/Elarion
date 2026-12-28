using Elarion.Abstractions;
using Elarion.Abstractions.Authorization;
using Elarion.Abstractions.Modules;

namespace Elarion.Devices.Updates.Operations;

/// <summary>
/// The DeviceUpdates module (spec 0131): the operations an operator, a page and a build call to add releases of device
/// software and to roll them out. Each requires the permission of its own name, which no role holds until the host grants it,
/// alone or through the sets <c>ElarionPermissionSets.DeviceUpdates.Read</c> and <c>.Operate</c>.
/// </summary>
/// <remarks>
/// They refuse a caller that is a device, whatever it is granted, and a caller in a tenant: releases and rollouts are the
/// whole application's. A host has the module when it names it (<c>[assembly: OptInModules("DeviceUpdates")]</c>, ADR-0317).
/// </remarks>
/// <example>
/// <code>
/// [assembly: OptInModules("Devices", "DeviceUpdates")]
///
/// builder.AddElarion(elarion =&gt; elarion.UseAuthorization(grants =&gt; grants
///     .Grant("operator", ElarionPermissionSets.DeviceUpdates.Operate)
///     .Grant("build", DeviceUpdatesModule.AddRelease)));
/// </code>
/// </example>
[AppModule("DeviceUpdates", OptIn = true)]
[PermissionSet("read", "Look at device updates",
    Description = "List the releases of device software, and the rollouts with their progress and failures. Changes nothing.",
    Permissions = [DeviceUpdatesModule.ListReleases, DeviceUpdatesModule.ListRollouts, DeviceUpdatesModule.ListFailures])]
[PermissionSet("operate", "Update devices",
    Description = "Look at releases and rollouts, add and delete a release, and start, stop and resume a rollout.",
    Permissions = [
        DeviceUpdatesModule.ListReleases, DeviceUpdatesModule.AddRelease, DeviceUpdatesModule.DeleteRelease,
        DeviceUpdatesModule.ListRollouts, DeviceUpdatesModule.ListFailures, DeviceUpdatesModule.StartRollout,
        DeviceUpdatesModule.StopRollout, DeviceUpdatesModule.ResumeRollout
    ])]
// It extends the module Devices and is nothing without it: it decides in one transaction with the devices and their history,
// so a contract between the two would only hide that. A host that has this module is meant to have that one.
#pragma warning disable ELMOD018
public static partial class DeviceUpdatesModule {
#pragma warning restore ELMOD018
    /// <summary>The operation <c>deviceUpdates.releases.list</c>, and its permission.</summary>
    public const string ListReleases = "deviceUpdates.releases.list";

    /// <summary>The operation <c>deviceUpdates.releases.add</c>, and its permission: the one a build needs.</summary>
    public const string AddRelease = "deviceUpdates.releases.add";

    /// <summary>The operation <c>deviceUpdates.releases.delete</c>, and its permission.</summary>
    public const string DeleteRelease = "deviceUpdates.releases.delete";

    /// <summary>The operation <c>deviceUpdates.rollouts.list</c>, and its permission.</summary>
    public const string ListRollouts = "deviceUpdates.rollouts.list";

    /// <summary>The operation <c>deviceUpdates.rollouts.failures</c>, and its permission.</summary>
    public const string ListFailures = "deviceUpdates.rollouts.failures";

    /// <summary>The operation <c>deviceUpdates.rollouts.start</c>, and its permission.</summary>
    public const string StartRollout = "deviceUpdates.rollouts.start";

    /// <summary>The operation <c>deviceUpdates.rollouts.stop</c>, and its permission.</summary>
    public const string StopRollout = "deviceUpdates.rollouts.stop";

    /// <summary>The operation <c>deviceUpdates.rollouts.resume</c>, and its permission.</summary>
    public const string ResumeRollout = "deviceUpdates.rollouts.resume";

    /// <summary>The policy of every operation of the module: the caller is no device. It holds also where Devices is switched off.</summary>
    public const string PeoplePolicy = "deviceUpdates.people";

    /// <summary>The first segments of the permissions on releases.</summary>
    internal const string Releases = "deviceUpdates.releases";

    /// <summary>The first segments of the permissions on rollouts.</summary>
    internal const string Rollouts = "deviceUpdates.rollouts";

    /// <summary>The transports of the module's operations, never an agent's own tool.</summary>
    internal const OperationTransports Transports =
        OperationTransports.Rpc | OperationTransports.Connection | OperationTransports.Mcp;
}

/// <summary>Refuses a caller that is a device (<see cref="DeviceUpdatesModule.PeoplePolicy"/>).</summary>
[AuthorizationPolicy(DeviceUpdatesModule.PeoplePolicy)]
internal sealed class PeopleOnlyPolicy : IAuthorizationPolicy {
    /// <inheritdoc />
    public ValueTask<bool> EvaluateAsync(AuthorizationContext context, CancellationToken ct) {
        return ValueTask.FromResult(context.User.GetDeviceId() is null);
    }
}
