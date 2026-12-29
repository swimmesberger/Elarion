using Elarion.Abstractions;
using Elarion.Abstractions.Connections;
using Elarion.Abstractions.Hosting;
using Elarion.AmbientTenant;

namespace Elarion.Devices;

/// <summary>
/// Asks one connected device and waits for its answer (spec 0133): a client call (<see cref="IClientCalls"/>) by the id of a
/// device the caller sees. For something the device is to do later as well, send a command (<see cref="IDeviceCommands"/>).
/// </summary>
/// <remarks>
/// It reaches a device on whichever node it is connected to. A device that only polls has no connection, so it is
/// <c>client.not_connected</c>, also while its presence is <see cref="DevicePresence.Online"/>. A call is neither an entry of
/// the device's history nor an event. Who may ask is for the operation that calls to decide; the module has none that does.
/// </remarks>
/// <example>
/// <code>
/// [ClientCall("valve.read")]
/// public sealed record ReadValve(int Samples) : IClientCall&lt;ValveReading&gt;;
///
/// Result&lt;ValveReading&gt; reading = await calls.CallAsync(valve.Id, new ReadValve(3), cancellationToken: ct);
/// </code>
/// </example>
[UsesCapability(ElarionCapability.Devices)]
public interface IDeviceCalls {
    /// <summary>Asks the device and waits for its answer.</summary>
    /// <typeparam name="TResult">What the device answers; inferred from <paramref name="call"/>.</typeparam>
    /// <param name="deviceId">The device's id.</param>
    /// <param name="call">The call with its arguments, at most 16 KB as JSON.</param>
    /// <param name="options">What this caller sets differently.</param>
    /// <param name="cancellationToken">Ends the wait. A call that has been sent is not taken back.</param>
    /// <returns>
    /// The answer; or <c>device.not_found</c>, <c>device.state</c> for a device that is not active, or an error with one of
    /// the <see cref="ClientCallErrorCodes"/>.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    /// The caller's unit of work has an open transaction, or no module of the host declares the call.
    /// </exception>
    /// <exception cref="ArgumentException">The arguments are too large, or the time is outside one to 60 seconds.</exception>
    ValueTask<Result<TResult>> CallAsync<TResult>(string deviceId, IClientCall<TResult> call, ClientCallOptions? options = null,
        CancellationToken cancellationToken = default);
}

/// <summary>The rules of <see cref="IDeviceCalls"/>.</summary>
internal sealed class DeviceCallService(IDeviceCredentialStore devices, IClientCalls calls, IServiceProvider services) : IDeviceCalls {
    /// <inheritdoc />
    public async ValueTask<Result<TResult>> CallAsync<TResult>(string deviceId, IClientCall<TResult> call,
        ClientCallOptions? options = null, CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrEmpty(deviceId);
        ArgumentNullException.ThrowIfNull(call);
        // Not on the caller's session, which would keep its database connection for as long as the device thinks.
        var device = await devices.FindAsync(deviceId, cancellationToken).ConfigureAwait(false);
        if (device is null || (TenantLabel.Read(services) is { } tenant && device.TenantId != tenant)) return DeviceErrors.NotFound;
        if (device.State != DeviceState.Active) return DeviceErrors.State(device.State);

        return await calls.CallAsync(ClientCallTarget.Principal(deviceId), call, options, cancellationToken).ConfigureAwait(false);
    }
}
