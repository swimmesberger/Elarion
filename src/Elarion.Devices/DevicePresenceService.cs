using Elarion.Abstractions.Connections;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Elarion.Devices;

/// <summary>
/// Writes the contacts of this node, marks devices that were silent for too long, and deletes old history (spec 0120,
/// ADR-0270). It runs on every node; the row of a device lets one of them mark it.
/// </summary>
internal sealed class DevicePresenceService(
    IServiceProvider services,
    DeviceContacts contacts,
    DeviceKinds kinds,
    DeviceOptions options,
    TimeProvider time,
    ILogger<DevicePresenceService> logger) : BackgroundService {
    /// <summary>How often it looks for a device that was not heard for a while: a return shows within seconds.</summary>
    internal static readonly TimeSpan Tick = TimeSpan.FromSeconds(2);

    /// <summary>How often every contact is written: with one tick on top it stays inside <see cref="DeviceContacts.Freshness"/>.</summary>
    internal static readonly TimeSpan WriteInterval = TimeSpan.FromSeconds(25);

    /// <summary>
    /// What a device gets on top of its limit, so that it is never marked early: the time a contact may wait to be written,
    /// and ten seconds for a slow write and clocks that differ.
    /// </summary>
    internal static readonly TimeSpan Margin = DeviceContacts.Freshness + TimeSpan.FromSeconds(10);

    private static readonly TimeSpan PurgeInterval = TimeSpan.FromHours(1);

    // A gap this long between two ticks means that the process did not run: a suspended machine.
    private static readonly TimeSpan Paused = TimeSpan.FromSeconds(30);

    private DateTimeOffset _lastTick;
    private DateTimeOffset? _listeningSince;
    private DateTimeOffset _nextPurge;
    private DateTimeOffset _nextWrite;

    // Not a constructor parameter: the host creates this service before its start checks run, and a store that cannot be
    // created would then hide what they say about the host.
    private IDevicePresenceStore Store => services.GetRequiredService<IDevicePresenceStore>();

    // Not a constructor parameter: a host without connections has none.
    private IClientConnectionRegistry? Registry => services.GetService<IClientConnectionRegistry>();

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        _ = Store; // a missing database registration stops the host here instead of being logged at each tick
        using var timer = new PeriodicTimer(Tick, time);
        do await RunOnceAsync(stoppingToken).ConfigureAwait(false);
        while (await WaitAsync(timer, stoppingToken).ConfigureAwait(false));
    }

    /// <inheritdoc />
    public override async Task StopAsync(CancellationToken cancellationToken) {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        // What was heard since the last write: the next node to judge should know it.
        await WriteAsync(all: true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>One tick.</summary>
    internal async Task RunOnceAsync(CancellationToken cancellationToken) {
        var now = time.GetUtcNow();
        if (now - _lastTick > Paused) _listeningSince = null;
        _lastTick = now;

        var all = now >= _nextWrite;
        var reached = await WriteAsync(all, cancellationToken).ConfigureAwait(false);
        if (all) {
            _nextWrite = now + WriteInterval;
            reached &= await MarkSilentAsync(now, cancellationToken).ConfigureAwait(false);
            // A node that could not write what it heard, or read what others did, must not judge anybody's silence.
            if (reached) _listeningSince ??= now;
        }

        if (!reached) _listeningSince = null;
        if (now >= _nextPurge && reached) {
            _nextPurge = now + PurgeInterval;
            await PurgeAsync(now, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async ValueTask<bool> WaitAsync(PeriodicTimer timer, CancellationToken stoppingToken) {
        try {
            return await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) {
            return false;
        }
    }

    private async ValueTask<bool> WriteAsync(bool all, CancellationToken cancellationToken) {
        foreach (var connection in Registry?.Connections ?? [])
            if (DevicePrincipal.GetDeviceId(connection.Connection.Principal) is { } deviceId)
                contacts.Heard(deviceId, connection.LastHeardAt);

        var due = contacts.Due(all);
        if (due.Count == 0) return true;
        try {
            var skipped = await Store.WriteContactsAsync(due, cancellationToken).ConfigureAwait(false);
            foreach (var contact in due)
                if (!skipped.Contains(contact.DeviceId))
                    contacts.Written(contact);
            return true;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested) {
            logger.LogWarning(ex, "The last contacts of {Count} devices could not be written; they are kept and written later.",
                due.Count);
            return false;
        }
        catch (Exception) {
            return false; // The host stops, whatever the database makes of that.
        }
    }

    private async ValueTask<bool> MarkSilentAsync(DateTimeOffset now, CancellationToken cancellationToken) {
        if (kinds.Limits.Count == 0) return true;

        // It is called without limits as well: that the database answers is what starts the time of the first one.
        var limits = kinds.Limits
            .Select(static limit => limit with { OfflineAfter = limit.OfflineAfter + Margin })
            .Where(limit => _listeningSince is { } since && now - since > limit.OfflineAfter)
            .ToArray();
        try {
            await Store.MarkSilentAsync(limits, now, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested) {
            logger.LogWarning(ex, "Silent devices could not be looked for; no device is marked offline until this works again.");
            return false;
        }
        catch (Exception) {
            return false; // The host stops, whatever the database makes of that.
        }
    }

    private async ValueTask PurgeAsync(DateTimeOffset now, CancellationToken cancellationToken) {
        try {
            await Store.DeleteHistoryAsync(now - options.HistoryRetention, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested) {
            logger.LogWarning(ex, "Old device history could not be deleted; it is tried again in {Interval}.", PurgeInterval);
        }
        catch (Exception) {
            // The host stops, whatever the database makes of that.
        }
    }
}
