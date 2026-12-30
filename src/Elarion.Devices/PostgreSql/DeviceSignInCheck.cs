using System.Security.Claims;
using Elarion.Abstractions.Identity;
using Elarion.Sql;

namespace Elarion.Devices.PostgreSql;

/// <summary>
/// The sign-in check of devices: one that was blocked, retired or paired again is let in no longer with what it signed in with
/// (spec 0111, FR-030 to FR-032; spec 0141, FR-016).
/// </summary>
/// <remarks>
/// It reads the devices' rows, one statement for all, and compares the pairing each signed in with. It looks only at principals
/// that say they are a device, never at a principal id: a person's may have the same text.
/// </remarks>
internal sealed class DeviceSignInCheck(ISqlOwnStoreDatabase catalog) : ISignInCheck {
    /// <inheritdoc />
    public async ValueTask<IReadOnlyCollection<ClaimsPrincipal>> FindEndedAsync(IReadOnlyList<ClaimsPrincipal> principals,
        CancellationToken cancellationToken) {
        var devices = new List<(ClaimsPrincipal Principal, string DeviceId)>();
        foreach (var principal in principals)
            if (DevicePrincipal.GetDeviceId(principal) is { } deviceId) devices.Add((principal, deviceId));
        if (devices.Count == 0) return [];

        var ids = devices.Select(static device => device.DeviceId).Distinct(StringComparer.Ordinal).ToArray();
        // The catalog: the devices of every tenant are in it.
        await using var session = await catalog.OpenSessionAsync(cancellationToken).ConfigureAwait(false);
        var rows = (await session.QueryAsync<DeviceRow>(
                $"{DeviceRow.Select} WHERE device_id = ANY({SqlArray.Of(ids)})", cancellationToken).ConfigureAwait(false))
            .ToDictionary(static row => row.DeviceId, StringComparer.Ordinal);
        return devices.Where(device => !Holds(device.Principal, rows.GetValueOrDefault(device.DeviceId)))
            .Select(static device => device.Principal).ToArray();
    }

    // A principal the application made without the pairing can only be checked against the state.
    private static bool Holds(ClaimsPrincipal principal, DeviceRow? row) {
        return row is { State: (short)DeviceState.Active }
               && (DevicePrincipal.GetGeneration(principal) is not { } generation || generation == row.CredentialGeneration);
    }
}
