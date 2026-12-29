using System.Text;
using System.Text.Json;
using Elarion.Abstractions;
using Elarion.Abstractions.Connections;
using Elarion.Abstractions.Serialization;
using Elarion.AmbientTenant;
using Elarion.ClientCommands;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Devices;

// What a device says about itself, and what is read of it.
internal sealed partial class DeviceService {
    // Enough to see the hour's reported entries behind those operators caused.
    private const int RecentEntries = DeviceHistoryLimits.EntriesPerHour * 2;

    private static readonly TimeSpan LongestUptime = TimeSpan.FromDays(36500);

    // What a slow network can add to a start computed from an uptime.
    private static readonly TimeSpan StartTolerance = TimeSpan.FromSeconds(10);

    // What the times lose when they are stored: an uptime that is repeated is not a shorter one.
    private static readonly TimeSpan UptimeTolerance = TimeSpan.FromMilliseconds(1);

    private IElarionJsonSerialization Json => services.GetService<IElarionJsonSerialization>()
        ?? throw new InvalidOperationException(
            "A device status needs the host's JSON contracts. Compose the host with AddElarion, or call AddElarionJson.");

    /// <inheritdoc />
    public async ValueTask<Result<DeviceReportReceipt>> ReportAsync(string deviceId, DeviceReport report,
        CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrEmpty(deviceId);
        ArgumentNullException.ThrowIfNull(report);
        if (CheckReport(report) is { } invalid) return invalid;

        await TenantLabel.SaveCallersRowsAsync(services, cancellationToken).ConfigureAwait(false);
        await using var work = await store.BeginAsync(cancellationToken).ConfigureAwait(false);
        var device = await LockCallersAsync(work, deviceId, cancellationToken).ConfigureAwait(false);
        if (device is null) return DeviceErrors.NotFound;
        if (device.State != DeviceState.Active) return DeviceErrors.State(device.State);

        var status = await work.LockStatusAsync(deviceId, cancellationToken).ConfigureAwait(false);
        // Under the lock of the device, so that nothing of an older link is written after something of a newer one.
        if (report.Link < status.Link) return DeviceErrors.LinkReplaced;

        contacts.Heard(deviceId);
        string? document = null;
        if (report.Status is { } reported) {
            document = Serialize(device.Kind, reported);
            if (document is null) return DeviceErrors.StatusInvalid;
        }

        var now = Now();
        var drafts = new List<DeviceHistoryDraft>();
        if (report.Uptime is { } uptime) {
            var started = now - uptime;
            started = started.AddTicks(-(started.Ticks % TimeSpan.TicksPerMicrosecond));
            // It runs for less long than it did: nothing but a new start does that. Or it began after the last report, and by more
            // than what a slow network makes it look like.
            if (status.UptimeAt is { } before && status.StartedAt is { } start
                                              && (uptime + UptimeTolerance < before - start
                                                  || (started > before && started - start > StartTolerance)))
                drafts.Add(new DeviceHistoryDraft {
                    DeviceId = deviceId, Kind = DeviceHistoryKinds.Restarted, At = now, Message = report.RestartReason
                });
            status = status with { StartedAt = started, UptimeAt = now };
        }

        using var inTenant = TenantLabel.Enter(services, device.TenantId);
        if (await ReportConfigurationAsync(device, report.Configuration, now, cancellationToken).ConfigureAwait(false) is { } failure)
            drafts.Add(failure);
        drafts.AddRange(await NewEntriesAsync(work, deviceId, report.Entries, now, cancellationToken).ConfigureAwait(false));
        var dropped = drafts.Count == 0
            ? 0
            : await AddReportedAsync(work, deviceId, drafts, now, cancellationToken).ConfigureAwait(false);
        var reportedNow = status with {
            SoftwareVersion = report.SoftwareVersion ?? status.SoftwareVersion,
            HardwareModel = report.HardwareModel ?? status.HardwareModel,
            ProtocolVersion = report.ProtocolVersion ?? status.ProtocolVersion,
            RestartReason = report.RestartReason ?? status.RestartReason
        };
        await work.PutStatusAsync(reportedNow, document, now, cancellationToken).ConfigureAwait(false);
        // Its return, if it was offline, is announced where the contact is written.
        if (document is not null || reportedNow.SoftwareVersion != status.SoftwareVersion
                                 || reportedNow.HardwareModel != status.HardwareModel
                                 || reportedNow.ProtocolVersion != status.ProtocolVersion)
            work.Announce(DeviceChange.Of(device with { Status = reportedNow }, kinds));
        await ReportCommandAsync(device, report.Command, now, cancellationToken).ConfigureAwait(false);
        // Last: where the versions and commands are committed apart, a crash in between repeats this part and not theirs.
        await work.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new DeviceReportReceipt { DroppedEntries = dropped };
    }

    /// <inheritdoc />
    public async ValueTask<Result<DeviceOpenWork>> TakeOpenWorkAsync(string deviceId, bool started = false,
        CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrEmpty(deviceId);
        var device = await store.FindAsync(deviceId, cancellationToken).ConfigureAwait(false);
        if (device is null || !IsCallers(device)) return DeviceErrors.NotFound;
        if (device.State != DeviceState.Active) return DeviceErrors.State(device.State);

        await TenantLabel.SaveCallersRowsAsync(services, cancellationToken).ConfigureAwait(false);
        using var inTenant = TenantLabel.Enter(services, device.TenantId);
        long? known = null;
        if (started && openWork.Serves(device.TenantId))
            known = (await openWork.FindConfigurationAsync(deviceId, cancellationToken).ConfigureAwait(false)).Applied ?? 0;
        return (await reader.ReadAsync(device.ToIdentity(), known, null, cancellationToken).ConfigureAwait(false)).Work;
    }

    // Answers the history entry of a version that failed anew.
    private async ValueTask<DeviceHistoryDraft?> ReportConfigurationAsync(DeviceEntry device,
        DeviceConfigurationReport? report, DateTimeOffset now, CancellationToken cancellationToken) {
        if (report is null || kinds.Find(device.Kind)?.Configuration is null || !openWork.Serves(device.TenantId)) return null;

        // Reports of a device come one after the other, under its lock, so only the version wanted can change in between.
        var before = await openWork.FindConfigurationAsync(device.Id, cancellationToken).ConfigureAwait(false);
        var after = before.After(report, now);
        if (after == before) return null;

        await openWork.PutConfigurationAsync(after, device.TenantId, cancellationToken).ConfigureAwait(false);
        if (after.Failed is not { } failed || failed == before.Failed) return null;
        var message = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{failed}: {report.Error}");
        return new DeviceHistoryDraft {
            DeviceId = device.Id, Kind = DeviceHistoryKinds.ConfigurationFailed, At = now,
            Message = message.Length > DeviceReportEntry.MaxMessageLength ? message[..DeviceReportEntry.MaxMessageLength] : message
        };
    }

    private async ValueTask ReportCommandAsync(DeviceEntry device, ClientCommandReport? report, DateTimeOffset now,
        CancellationToken cancellationToken) {
        if (report is null || !openWork.Serves(device.TenantId)) return;
        var principal = new CommandPrincipal(device.Id, device.TenantId);
        if (report.State == ClientCommandState.Running)
            await commands.RunAsync(report.Id, principal, now, cancellationToken).ConfigureAwait(false);
        else
            await commands.EndAsync(report.Id, principal, report.State,
                report.State == ClientCommandState.Succeeded ? report.Result?.GetRawText() : null,
                report.State == ClientCommandState.Failed ? report.Error : null, now, cancellationToken)
                .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<DeviceStatus<TStatus>?> GetStatusAsync<TStatus>(string deviceId,
        CancellationToken cancellationToken = default) {
        if (await FindAsync(deviceId, cancellationToken).ConfigureAwait(false) is null
            || await store.FindStatusAsync(deviceId, cancellationToken).ConfigureAwait(false) is not { } status)
            return null;

        return new DeviceStatus<TStatus> { Value = Read<TStatus>(status.Json), ReportedAt = status.At };
    }

    private TStatus Read<TStatus>(string json) {
        // Any host can read the JSON itself, also one without a contract for it.
        if (typeof(TStatus) == typeof(JsonElement)) {
            using var document = JsonDocument.Parse(json);
            return (TStatus)(object)document.RootElement.Clone();
        }

        // Only an object is ever stored.
        return JsonSerializer.Deserialize(json, Json.GetTypeInfo<TStatus>())!;
    }

    /// <inheritdoc />
    public async ValueTask<DeviceHistoryPage> ListHistoryAsync(string deviceId, DeviceHistoryQuery? query = null,
        CancellationToken cancellationToken = default) {
        query ??= new DeviceHistoryQuery();
        ArgumentOutOfRangeException.ThrowIfLessThan(query.Limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(query.Limit, DeviceHistoryQuery.MaxLimit);
        if (await FindAsync(deviceId, cancellationToken).ConfigureAwait(false) is null)
            return new DeviceHistoryPage { Items = [] };

        var entries = await store.ListHistoryAsync(deviceId, query.Before, query.Limit + 1, cancellationToken)
            .ConfigureAwait(false);
        var items = entries.Take(query.Limit).ToArray();
        return new DeviceHistoryPage { Items = items, Next = entries.Count > query.Limit ? items[^1].Id : null };
    }

    private static async ValueTask<IReadOnlyList<DeviceHistoryDraft>> NewEntriesAsync(IDeviceWork work, string deviceId,
        IReadOnlyList<DeviceReportEntry> entries, DateTimeOffset now, CancellationToken cancellationToken) {
        if (entries.Count == 0) return [];

        var keys = entries.Select(static entry => entry.Key).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var known = keys.Count == 0
            ? new HashSet<string>(StringComparer.Ordinal)
            : (await work.FindHistoryKeysAsync(deviceId, keys, cancellationToken).ConfigureAwait(false))
            .ToHashSet(StringComparer.Ordinal);
        return entries.Where(entry => entry.Key is null || known.Add(entry.Key))
            .Select(entry => new DeviceHistoryDraft {
                DeviceId = deviceId, Source = DeviceHistorySource.Device, Kind = entry.Kind, At = now,
                DeviceAt = entry.At?.ToUniversalTime(), Message = entry.Message, Data = entry.Data?.GetRawText(),
                Key = entry.Key
            }).ToArray();
    }

    // Answers how many of the device's own entries were dropped.
    private static async ValueTask<int> AddReportedAsync(IDeviceWork work, string deviceId,
        List<DeviceHistoryDraft> drafts, DateTimeOffset now, CancellationToken cancellationToken) {
        var recent = await work.ListRecentHistoryAsync(deviceId, now - TimeSpan.FromHours(1), RecentEntries, cancellationToken)
            .ConfigureAwait(false);
        // What a device says is what it can repeat without end, whoever the entry is by.
        var reported = recent.Count(static entry => entry.Source == DeviceHistorySource.Device
                                                    || entry.Kind is DeviceHistoryKinds.Restarted or DeviceHistoryKinds.ConfigurationFailed);
        var room = Math.Max(0, DeviceHistoryLimits.EntriesPerHour - reported);
        var kept = drafts.Take(room).ToList();
        if (kept.Count < drafts.Count && !recent.Any(static entry => entry is {
                Source: DeviceHistorySource.Elarion, Kind: DeviceHistoryKinds.EntriesDropped
            }))
            kept.Add(new DeviceHistoryDraft { DeviceId = deviceId, Kind = DeviceHistoryKinds.EntriesDropped, At = now });
        if (kept.Count > 0) await work.AddHistoryAsync(kept, cancellationToken).ConfigureAwait(false);
        return drafts.Skip(room).Count(static draft => draft.Source == DeviceHistorySource.Device);
    }

    // The JSON of a status, or null when it is no object, too large, or JSON that is not of the kind's type.
    private string? Serialize(string kind, object status) {
        var declared = kinds.Find(kind)?.StatusType;
        string json;
        if (status is JsonElement element) {
            if (element.ValueKind != JsonValueKind.Object) return null;
            json = element.GetRawText();
            if (Encoding.UTF8.GetByteCount(json) > DeviceReport.MaxStatusBytes) return null;
            if (declared is not null && declared != typeof(JsonElement))
                try {
                    // Kept as it was sent: newer firmware may say more than the type knows.
                    JsonSerializer.Deserialize(json, Json.GetTypeInfo(declared));
                }
                catch (JsonException) {
                    return null;
                }

            return json;
        }

        if (declared is not null && !declared.IsInstanceOfType(status))
            throw new ArgumentException(
                $"The status of a device of kind '{kind}' is a {declared}, not a {status.GetType()}.", nameof(status));

        json = JsonSerializer.Serialize(status, Json.GetTypeInfo(declared ?? status.GetType()));
        return json.StartsWith('{') && Encoding.UTF8.GetByteCount(json) <= DeviceReport.MaxStatusBytes ? json : null;
    }

    private static AppError? CheckReport(DeviceReport report) {
        if (!Fits(report.SoftwareVersion, DeviceReport.MaxVersionLength)
            || !Fits(report.HardwareModel, DeviceReport.MaxVersionLength)
            || !Fits(report.ProtocolVersion, DeviceReport.MaxVersionLength))
            return DeviceErrors.ReportInvalid(
                "The versions and the hardware model of a device report are at most 64 characters each.");
        if (!Fits(report.RestartReason, DeviceReport.MaxReasonLength))
            return DeviceErrors.ReportInvalid("The restart reason of a device report is at most 200 characters.");
        if (report.Uptime is { } uptime && (uptime < TimeSpan.Zero || uptime > LongestUptime))
            return DeviceErrors.ReportInvalid("The uptime of a device report is not negative and at most 100 years.");

        if (report.Configuration is { } configuration && (configuration.Applied is < 0 or > DeviceConfigurationLimits.MaxVersion
                                                          || configuration.Failed is < 1 or > DeviceConfigurationLimits.MaxVersion
                                                          || !Fits(configuration.Error, DeviceConfigurationLimits.MaxErrorLength)))
            return DeviceErrors.ReportInvalid(
                "A configuration version is not negative and at most 2^53 - 1, one that failed is at least 1, and its error at "
                + "most 500 characters.");
        if (report.Command is { } command) {
            if (command.State is not (ClientCommandState.Running or ClientCommandState.Succeeded or ClientCommandState.Failed))
                return DeviceErrors.ReportInvalid("A device reports a command as Running, Succeeded or Failed.");
            if (!Fits(command.Error, ClientCommandLimits.MaxErrorLength))
                return DeviceErrors.ReportInvalid("The error of a command is at most 500 characters.");
            if (command.Result is { } result && (result.ValueKind == JsonValueKind.Undefined
                                                 || Encoding.UTF8.GetByteCount(result.GetRawText()) > ClientCommandLimits.MaxBytes))
                return DeviceErrors.ReportInvalid("The result of a command is JSON of at most 16 KB.");
        }

        foreach (var entry in report.Entries) {
            if (!IsKind(entry.Kind))
                return DeviceErrors.ReportInvalid(
                    "The kind of a history entry is 1 to 64 lowercase letters, digits, '-' and '.', starting with a letter.");
            if (!Fits(entry.Message, DeviceReportEntry.MaxMessageLength))
                return DeviceErrors.ReportInvalid("The message of a history entry is at most 500 characters.");
            if (entry.Key is not null && (entry.Key.Length == 0 || !Fits(entry.Key, DeviceReportEntry.MaxKeyLength)))
                return DeviceErrors.ReportInvalid("The key of a history entry is 1 to 64 characters.");
            if (entry.Data is { } data && (data.ValueKind != JsonValueKind.Object
                                           || Encoding.UTF8.GetByteCount(data.GetRawText()) > DeviceReportEntry.MaxDataBytes))
                return DeviceErrors.ReportInvalid("The data of a history entry is a JSON object of at most 4 KB.");
        }

        return null;
    }

    // PostgreSQL stores no text with a null character.
    private static bool Fits(string? text, int length) {
        return text is null || (text.Length <= length && !text.Contains('\0'));
    }
}
