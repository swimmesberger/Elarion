using System.Collections.Frozen;
using System.ComponentModel;
using Elarion.Scheduling;
using Microsoft.Extensions.Configuration;

namespace Elarion.Devices;

/// <summary>The kinds the application's modules declare, under what the host's configuration says about them.</summary>
/// <remarks>For the packages beside <c>Elarion.Devices</c>, such as the one that serves the device protocol.</remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class DeviceKinds {
    /// <summary>The configuration section with one section per kind.</summary>
    public const string Section = "Elarion:Devices:Kinds";

    internal static readonly TimeSpan ShortestLimit = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan LongestLimit = TimeSpan.FromDays(90);

    private readonly FrozenDictionary<string, DeviceKindDescriptor> _declared;
    private readonly FrozenDictionary<string, TimeSpan> _limits;

    internal DeviceKinds(IEnumerable<DeviceKindDescriptor> declared, IConfiguration? configuration = null) {
        var kinds = new Dictionary<string, DeviceKindDescriptor>(StringComparer.Ordinal);
        var limits = new Dictionary<string, TimeSpan>(StringComparer.Ordinal);
        foreach (var kind in declared) {
            if (kinds.TryGetValue(kind.Name, out var other) && other.Type != kind.Type)
                throw new InvalidOperationException(
                    $"The device kind '{kind.Name}' is declared twice, by {other.Type} and by {kind.Type}. Name one of them "
                    + "differently: a kind has one type of status.");

            kinds[kind.Name] = kind;
            if (kind.OfflineAfter is { } limit) limits[kind.Name] = limit;
        }

        foreach (var section in configuration?.GetSection(Section).GetChildren() ?? [])
            if (section["OfflineAfter"] is { Length: > 0 } text)
                // The keys of a configuration have no case, and a kind is lowercase.
                limits[section.Key.ToLowerInvariant()] = ReadLimit(section.Path, text);

        _declared = kinds.ToFrozenDictionary(StringComparer.Ordinal);
        _limits = limits.ToFrozenDictionary(StringComparer.Ordinal);
        Limits = _limits.Select(static limit => new DeviceSilenceLimit(limit.Key, limit.Value)).ToArray();
        LimitedKinds = [.. _limits.Keys];
    }

    /// <summary>The kinds that have a limit.</summary>
    internal IReadOnlyList<DeviceSilenceLimit> Limits { get; }

    /// <summary>The names of <see cref="Limits"/>.</summary>
    internal string[] LimitedKinds { get; }

    /// <summary>The kinds the application declares, by name.</summary>
    public IEnumerable<DeviceKindDescriptor> Declared => _declared.Values.OrderBy(static kind => kind.Name, StringComparer.Ordinal);

    /// <summary>The declaration of a kind, or <see langword="null"/> when no module declares it.</summary>
    public DeviceKindDescriptor? Find(string kind) {
        return _declared.GetValueOrDefault(kind);
    }

    /// <summary>Whether devices of the kind can be offline.</summary>
    public bool HasLimit(string kind) {
        return _limits.ContainsKey(kind);
    }

    /// <summary>For how long a device of the kind may be silent; null when it has no limit.</summary>
    public TimeSpan? OfflineAfter(string kind) {
        return _limits.TryGetValue(kind, out var limit) ? limit : null;
    }

    /// <summary>Whether a device is there (ADR-0270): the mark in its row decides, never the clock of the one who asks.</summary>
    internal DevicePresence PresenceOf(DeviceEntry device) {
        if (device.State != DeviceState.Active || device.Status is not { } status || !_limits.ContainsKey(device.Kind))
            return DevicePresence.Unknown;
        if (status.OfflineSince is not null) return DevicePresence.Offline;
        return status.LastSeenAt is { } seen && (status.WatchedFrom is not { } from || seen >= from)
            ? DevicePresence.Online
            : DevicePresence.Unknown;
    }

    private static TimeSpan ReadLimit(string path, string text) {
        TimeSpan limit;
        try {
            limit = Durations.Parse(text);
        }
        catch (Exception ex) when (ex is FormatException or OverflowException) {
            throw new InvalidOperationException($"'{path}:OfflineAfter' is no duration: {ex.Message}", ex);
        }

        return limit >= ShortestLimit && limit <= LongestLimit
            ? limit
            : throw new InvalidOperationException($"'{path}:OfflineAfter' must be between one minute and 90 days, not '{text}'.");
    }
}

/// <summary>For how long a device of a kind may be silent.</summary>
internal sealed record DeviceSilenceLimit(string Kind, TimeSpan OfflineAfter);
