using System.Text.Json;
using Elarion.Abstractions.Pipeline;
using Elarion.Abstractions.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Elarion.Devices;

/// <summary>
/// Reads what is open for a device, for a link and for a device that asks (spec 0121): the command it has or gets next, and,
/// from the application, a newer configuration.
/// </summary>
internal sealed class DeviceOpenWorkReader(
    IDeviceOpenWorkStore store,
    DeviceKinds kinds,
    TimeProvider time,
    IServiceProvider services,
    ILogger<DeviceOpenWorkReader>? logger = null) {
    /// <summary>When a source that failed is asked again.</summary>
    internal static readonly TimeSpan SourceRetry = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(1);

    private readonly ILogger _logger = logger ?? NullLogger<DeviceOpenWorkReader>.Instance;

    /// <param name="device">The device.</param>
    /// <param name="known">
    /// The version it has or was sent; null to go by what it reported, without the version it reported as failed.
    /// </param>
    /// <param name="sent">The command that was sent and is not to be answered again.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>What is open, and when to look again although nothing changed.</returns>
    public async ValueTask<(DeviceOpenWork Work, DateTimeOffset? LookAgainAt)> ReadAsync(DeviceIdentity device, long? known,
        Guid? sent, CancellationToken cancellationToken) {
        if (!store.Serves(device.TenantId)) return (new DeviceOpenWork(), null);

        var now = DeviceTimes.Now(time);
        var (entry, next, comesSoon) = await store.TakeOpenAsync(device.Id, now, cancellationToken).ConfigureAwait(false);
        var lookAgainAt = next?.OverdueAt;
        // Whoever sends to the device in this moment keeps its overdue command from ending.
        if (comesSoon || lookAgainAt <= now) lookAgainAt = now + Soon;
        // In its last seconds only an outcome is waited for (FR-012).
        var command = next is null || next.Id == sent || now >= next.ExpiresAt
            ? null
            : new DeviceCommandToRun {
                Id = next.Id, Name = next.Name, Arguments = JsonElement.Parse(next.Arguments), ExpiresAt = next.ExpiresAt,
                RunsFor = next.RunsFor
            };
        DeviceConfigurationContent? configuration = null;
        var wanted = entry.Wanted;
        if (kinds.Find(device.Kind)?.Configuration is { } source
            && (known is { } version ? wanted > version : wanted > (entry.Applied ?? 0) && wanted != entry.Failed)) {
            // The version was read before the content, so the content is never older than it (FR-004).
            configuration = await ReadContentAsync(source, device, wanted, cancellationToken).ConfigureAwait(false);
            if (configuration is null) {
                var retry = time.GetUtcNow() + SourceRetry;
                lookAgainAt = lookAgainAt < retry ? lookAgainAt : retry;
            }
        }

        return (new DeviceOpenWork { Configuration = configuration, Command = command }, lookAgainAt);
    }

    private async ValueTask<DeviceConfigurationContent?> ReadContentAsync(DeviceConfigurationDescriptor source,
        DeviceIdentity device, long version, CancellationToken cancellationToken) {
        try {
            var json = services.GetRequiredService<IElarionJsonSerialization>();
            // A savepoint, when a unit of work is open: a statement that fails in the source must not end it.
            await using var part = services.GetService<IUnitOfWork>() is { } unitOfWork
                ? await unitOfWork.BeginAsync(UnitOfWorkOptions.Default, cancellationToken).ConfigureAwait(false)
                : null;
            var content = await source.ReadAsync(services, device, json, cancellationToken).ConfigureAwait(false);
            if (part is not null) await part.CommitAsync(cancellationToken).ConfigureAwait(false);
            if (!content.IsSuccess) {
                _logger.LogWarning(
                    "Version {Version} of the configuration of device {DeviceId} of kind {Kind} was not answered: {Error} "
                    + "The device keeps what it has and it is asked for again.",
                    version, device.Id, device.Kind, content.Error.Message);
                return null;
            }

            var bytes = content.Value;
            if (bytes.Length > DeviceConfigurationLimits.MaxBytes || bytes[0] != (byte)'{') {
                _logger.LogWarning(
                    "Version {Version} of the configuration of device {DeviceId} of kind {Kind} has {Size} bytes of JSON; it "
                    + "must be a JSON object of at most {Limit}. The device keeps what it has and it is asked for again.",
                    version, device.Id, device.Kind, bytes.Length, DeviceConfigurationLimits.MaxBytes);
                return null;
            }

            return new DeviceConfigurationContent { Version = version, Content = JsonElement.Parse(bytes) };
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested) {
            _logger.LogWarning(ex,
                "Version {Version} of the configuration of device {DeviceId} of kind {Kind} could not be read. The device keeps "
                + "what it has and it is asked for again.", version, device.Id, device.Kind);
            return null;
        }
    }
}

/// <summary>The times devices are written with.</summary>
internal static class DeviceTimes {
    /// <summary>Whole microseconds, as PostgreSQL stores it, so that what a call answers is what a later one reads.</summary>
    public static DateTimeOffset Now(TimeProvider time) {
        var now = time.GetUtcNow();
        return now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
    }
}
