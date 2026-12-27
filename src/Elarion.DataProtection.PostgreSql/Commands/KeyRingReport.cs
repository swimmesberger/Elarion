using System.Text.Json.Serialization;

namespace Elarion.DataProtection.PostgreSql;

/// <summary>What <c>key-ring check --json</c> writes: ids, names and dates.</summary>
internal sealed record KeyRingReport {
    public required bool Opens { get; init; }

    public required string? Problem { get; init; }

    /// <summary>The application name of this host.</summary>
    public required string ApplicationName { get; init; }

    /// <summary>The application names in the database: one, or none while the key ring is empty.</summary>
    public required IReadOnlyList<string> RecordedApplicationNames { get; init; }

    public required string MasterKeyId { get; init; }

    public required string? PreviousMasterKeyId { get; init; }

    public required IReadOnlyList<KeyRingReportEntry> Entries { get; init; }
}

/// <summary>An entry in the report; the dates of a key are missing when it does not open.</summary>
internal sealed record KeyRingReportEntry {
    public required string Name { get; init; }

    public required bool Opens { get; init; }

    public required DateTimeOffset StoredAt { get; init; }

    public required IReadOnlyList<string> MasterKeyIds { get; init; }

    public DateTimeOffset? ActivatesAt { get; init; }

    public DateTimeOffset? ExpiresAt { get; init; }

    public bool IsRevoked { get; init; }

    public static KeyRingReportEntry From(OpenedKeyRingEntry entry, OpenedKeyRing ring) {
        var key = entry.Element is { } element && KeyRingElement.IsKey(element) ? element : null;
        return new KeyRingReportEntry {
            Name = entry.Name,
            Opens = entry.State == KeyRingEntryState.Opens,
            StoredAt = entry.StoredAt,
            MasterKeyIds = entry.MasterKeyIds,
            ActivatesAt = key is null ? null : KeyRingElement.Date(key, "activationDate"),
            ExpiresAt = key is null ? null : KeyRingElement.Date(key, "expirationDate"),
            IsRevoked = key is not null && KeyRingElement.IsRevoked(key, ring.Elements)
        };
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(KeyRingReport))]
internal sealed partial class KeyRingJsonContext : JsonSerializerContext;
