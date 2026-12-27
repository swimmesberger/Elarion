using System.Threading.Channels;
using Elarion.Abstractions.Connections;
using Elarion.Sql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Elarion.Devices.PostgreSql;

/// <summary>
/// Ends this node's connections of a device that was blocked, retired or paired again (spec 0111, FR-030 to FR-032): when
/// the notice of the change arrives, when the device connects, and for all connected devices at an interval, because a
/// notice can be lost.
/// </summary>
/// <remarks>
/// It asks the device's row each time and compares the pairing the connection signed in with. It looks only at connections
/// whose principal says it is a device, never at a principal id: a person's may have the same text. A host without
/// connections has no registry, and then it does nothing.
/// </remarks>
internal sealed class DeviceConnectionGuard(
    IServiceProvider services,
    IServiceScopeFactory scopeFactory,
    TimeProvider time,
    ILogger<DeviceConnectionGuard> logger,
    ISqlHints? hints = null) : BackgroundService, IClientConnectionObserver, ISqlHintListener {
    /// <summary>How often all connected devices are read. The spec allows 60 seconds, the read and the close included.</summary>
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(50);

    // A device id, or null for every connected device.
    private readonly Channel<string?> _due = Channel.CreateUnbounded<string?>(
        new UnboundedChannelOptions { SingleReader = true });

    // Not a constructor parameter: the registry asks for its observers, and this is one.
    private IClientConnectionRegistry? Registry => services.GetService<IClientConnectionRegistry>();

    /// <inheritdoc />
    public void Received(string name) {
        _due.Writer.TryWrite(name);
    }

    /// <inheritdoc />
    public void Listening() {
        CheckAll();
    }

    /// <inheritdoc />
    public async ValueTask OnConnectedAsync(IClientConnectionSink connection, CancellationToken ct = default) {
        // It is in the registry by now, so a change that commits after this read finds it there.
        if (Claimed.Of(connection) is { } claimed) await CheckAsync([claimed], ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask OnDisconnectedAsync(ClientConnection connection, ClientConnectionEnd end,
        CancellationToken ct = default) {
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask OnIdentityPromotedAsync(ClientConnection previous, ClientConnection current,
        CancellationToken ct = default) {
        return Registry is { } registry && registry.TryGet(current.ConnectionId, out var connection)
            ? OnConnectedAsync(connection, ct)
            : ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        if (Registry is not { } registry) return;

        var listening = hints?.Listen(DeviceChangeNotice.Channel, this);
        var timer = time.CreateTimer(static state => ((DeviceConnectionGuard)state!).CheckAll(), this, Interval, Interval);
        try {
            while (await _due.Reader.WaitToReadAsync(stoppingToken).ConfigureAwait(false))
                await CheckDueAsync(registry, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) {
            // The host stops, and its connections end with it.
        }
        finally {
            await timer.DisposeAsync().ConfigureAwait(false);
            if (listening is not null) await listening.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void CheckAll() {
        _due.Writer.TryWrite(null);
    }

    private async Task CheckDueAsync(IClientConnectionRegistry registry, CancellationToken cancellationToken) {
        var all = false;
        var changed = new HashSet<string>(StringComparer.Ordinal);
        while (_due.Reader.TryRead(out var deviceId))
            if (deviceId is null) all = true;
            else changed.Add(deviceId);

        var connected = new List<Claimed>();
        foreach (var connection in registry.Connections)
            if (Claimed.Of(connection) is { } claimed && (all || changed.Contains(claimed.DeviceId)))
                connected.Add(claimed);
        if (connected.Count == 0) return;

        try {
            await CheckAsync(connected, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested) {
            logger.LogWarning(ex,
                "The state of connected devices could not be read; all of them are checked again within {Interval}.", Interval);
        }
        catch (Exception) {
            // The host stops, whatever the database makes of that.
        }
    }

    private async ValueTask CheckAsync(List<Claimed> connected, CancellationToken cancellationToken) {
        var ids = connected.Select(static claimed => claimed.DeviceId).Distinct(StringComparer.Ordinal).ToArray();
        await using var scope = scopeFactory.CreateAsyncScope();
        // The catalog: the devices of every tenant are in it.
        await using var session = await scope.ServiceProvider.GetRequiredService<ISqlCatalogDatabase>()
            .OpenSessionAsync(cancellationToken).ConfigureAwait(false);
        var rows = (await session.QueryAsync<DeviceRow>(
                $"{DeviceRow.Select} WHERE device_id = ANY({SqlArray.Of(ids)})", cancellationToken).ConfigureAwait(false))
            .ToDictionary(static row => row.DeviceId, StringComparer.Ordinal);

        foreach (var (connection, deviceId, generation) in connected) {
            var row = rows.GetValueOrDefault(deviceId);
            // A principal the application made without the pairing can only be checked against the state.
            if (row is { State: (short)DeviceState.Active }
                && (generation is null || generation == row.CredentialGeneration)) continue;
            await EndAsync(connection, deviceId).ConfigureAwait(false);
        }
    }

    private async ValueTask EndAsync(IClientConnectionSink connection, string deviceId) {
        var connectionId = connection.Connection.ConnectionId;
        logger.LogInformation(
            "Ending connection {ConnectionId}: device {DeviceId} was blocked, retired or paired again.", connectionId, deviceId);
        try {
            // Not the caller's token: once decided, the connection ends.
            await connection.CloseAsync(ClientConnectionCloseReason.Revoked, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) {
            // One connection that cannot close must not keep the others open.
            logger.LogWarning(ex, "Closing connection {ConnectionId} of device {DeviceId} failed.", connectionId, deviceId);
        }
    }

    /// <summary>A connection whose principal says it is a device, and the pairing it signed in with.</summary>
    private sealed record Claimed(IClientConnectionSink Connection, string DeviceId, int? Generation) {
        public static Claimed? Of(IClientConnectionSink connection) {
            var principal = connection.Connection.Principal;
            return DevicePrincipal.GetDeviceId(principal) is { } deviceId
                ? new Claimed(connection, deviceId, DevicePrincipal.GetGeneration(principal))
                : null;
        }
    }
}
