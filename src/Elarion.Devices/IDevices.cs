using Elarion.Abstractions.Hosting;
using Elarion.Abstractions;

namespace Elarion.Devices;

/// <summary>
/// The devices of an application (spec 0111, ADR-0269): each a row with a kind, a name and a state, which exists before the
/// device is paired, so the application keys its own tables by the device's id from the first moment.
/// </summary>
/// <remarks>
/// <para>
/// On a host with one database every call writes in the caller's unit of work, and commits when it returns if there is
/// none. Under a store per tenant the devices are in the catalog, so each call is a transaction of its own.
/// </para>
/// <para>
/// A device belongs to the tenant it was created in. A caller in a tenant sees and changes only that tenant's devices; a
/// caller in none, such as a device that is about to be paired, or in the system scope sees all of them.
/// </para>
/// <para>
/// Who may call is the application's decision: these are services for its handlers, not operations. Expected failures are
/// results with a code of <see cref="DeviceErrorCodes"/>.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// // An operator's handler: the device and the application's own row commit together.
/// var created = await devices.CreateAsync(new DeviceCreateOptions { Kind = "greenhouse.valve", Name = "North 3" }, ct);
/// if (!created.IsSuccess) return created.Error;
/// await db.InsertAsync(new ValveRow { DeviceId = created.Value.Id, BedId = command.BedId }, ct);
/// return await devices.IssueCodeAsync(created.Value.Id, cancellationToken: ct);
/// </code>
/// </example>
[UsesCapability(ElarionCapability.Devices)]
public interface IDevices {
    /// <summary>Creates a <see cref="DeviceState.Pending"/> device.</summary>
    ValueTask<Result<Device>> CreateAsync(DeviceCreateOptions create, CancellationToken cancellationToken = default);

    /// <summary>The device with this id, or <see langword="null"/>.</summary>
    ValueTask<Device?> FindAsync(string deviceId, CancellationToken cancellationToken = default);

    /// <summary>One page of the devices, in the order of their ids.</summary>
    ValueTask<DevicePage> ListAsync(DeviceQuery? query = null, CancellationToken cancellationToken = default);

    /// <summary>Gives the device another name.</summary>
    ValueTask<Result<Device>> RenameAsync(string deviceId, string name, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets the kind of a device that an earlier version paired and that so far has the kind
    /// <see cref="Device.UnassignedKind"/>. It can be set once.
    /// </summary>
    ValueTask<Result<Device>> AssignKindAsync(string deviceId, string kind, CancellationToken cancellationToken = default);

    /// <summary>Keeps an active device out until <see cref="UnblockAsync"/>. It keeps its credential.</summary>
    ValueTask<Result<Device>> BlockAsync(string deviceId, CancellationToken cancellationToken = default);

    /// <summary>Lets a blocked device in again, with the credential it has.</summary>
    ValueTask<Result<Device>> UnblockAsync(string deviceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Takes the device out of service for good: its credential and its codes are deleted, its hardware id is free, and the
    /// row stays.
    /// </summary>
    ValueTask<Result<Device>> RetireAsync(string deviceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Issues a pairing code for a pending or an active device; every earlier code of the device stops working. Pairing an
    /// active device again replaces its credential.
    /// </summary>
    ValueTask<Result<DevicePairingCode>> IssueCodeAsync(string deviceId, DeviceCodeOptions? codeOptions = null,
        CancellationToken cancellationToken = default);

    /// <summary>Withdraws every code of the device; answers whether one of them still worked.</summary>
    ValueTask<bool> RevokeCodesAsync(string deviceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Pairs the device that sends a code: uses the code up, stores the device's credential and hardware id, and makes the
    /// device <see cref="DeviceState.Active"/>, all or nothing.
    /// </summary>
    /// <remarks>
    /// Call it from an operation that needs no signed-in caller and is rate-limited. A device that sent a token of its own
    /// may repeat the request until the code would have expired: the same code with the same token gets the same answer
    /// and changes nothing, so a lost answer costs no visit.
    /// </remarks>
    ValueTask<Result<DevicePairing>> PairAsync(DevicePairingRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Stores a new token beside the current one of an active device. Both sign it in until the new one did once; then only
    /// the new one does.
    /// </summary>
    /// <param name="deviceId">The device, usually the caller (<see cref="DeviceCurrentUserExtensions.GetDeviceId"/>).</param>
    /// <param name="token">The token the device made, so that it can repeat the request; Elarion makes one when it is null.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    ValueTask<Result<DeviceTokenReplacement>> ReplaceTokenAsync(string deviceId, string? token = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Brings along a device the application paired before, with the hash of the token it has. Importing a device again
    /// changes nothing, whatever happened to it since.
    /// </summary>
    ValueTask<Result<Device>> ImportAsync(DeviceImport device, CancellationToken cancellationToken = default);

    /// <summary>
    /// Stores what an active device says about itself, in the caller's unit of work. That it made contact counts at once,
    /// also when the unit of work is rolled back.
    /// </summary>
    /// <remarks>
    /// The newest report wins. More than <see cref="DeviceHistoryLimits.EntriesPerHour"/> entries an hour are dropped and
    /// counted in the answer; the report succeeds, so a device in a boot loop does not send it again.
    /// </remarks>
    /// <param name="deviceId">The device, usually the caller (<see cref="DeviceCurrentUserExtensions.GetDeviceId"/>).</param>
    /// <param name="report">What it says.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <exception cref="ArgumentException">The status is not of the type the device's kind declares.</exception>
    /// <example>
    /// <code>
    /// await devices.ReportAsync(user.GetDeviceId()!, new DeviceReport {
    ///     SoftwareVersion = "2.4.1", Uptime = command.Uptime, Status = new ValveStatus { Open = true },
    ///     Entries = [new DeviceReportEntry { Kind = "sensor.failed", Message = "no answer on I2C 0x44" }]
    /// }, ct);
    /// </code>
    /// </example>
    ValueTask<Result<DeviceReportReceipt>> ReportAsync(string deviceId, DeviceReport report,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// What is open for an active device now: a newer configuration and the command that is next. For a device that asks, as
    /// after a report over HTTP; one that holds a link is sent it (<see cref="IDeviceLinks"/>).
    /// </summary>
    /// <param name="deviceId">The device, usually the caller.</param>
    /// <param name="started">
    /// Whether the device started or connected anew: then it is also answered a version it failed to apply before.
    /// </param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>What is open; or <c>device.not_found</c>, or <c>device.state</c> for a device that is not active.</returns>
    ValueTask<Result<DeviceOpenWork>> TakeOpenWorkAsync(string deviceId, bool started = false,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The newest status of a device; <see langword="null"/> when it never reported one, or does not exist.
    /// </summary>
    /// <typeparam name="TStatus">The type its kind declares, or <see cref="System.Text.Json.JsonElement"/>.</typeparam>
    ValueTask<DeviceStatus<TStatus>?> GetStatusAsync<TStatus>(string deviceId,
        CancellationToken cancellationToken = default);

    /// <summary>One page of a device's history, the newest entry first; empty for a device that does not exist.</summary>
    ValueTask<DeviceHistoryPage> ListHistoryAsync(string deviceId, DeviceHistoryQuery? query = null,
        CancellationToken cancellationToken = default);
}
