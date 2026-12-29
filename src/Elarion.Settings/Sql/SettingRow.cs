using Elarion.Sql;

namespace Elarion.Settings.Sql;

/// <summary>
/// One persisted setting, a row of <c>elarion_settings</c>, the table the package's migration stream creates
/// (ADR-0145). Keyed by <c>(Kind, Owner, Key)</c>; a scope without an owner (global) stores an empty
/// <see cref="Owner"/>, because a key column cannot be nullable.
/// </summary>
[SqlRecord("elarion_settings")]
internal sealed partial record SettingRow {
    /// <summary>The scope kind (<c>"global"</c>, <c>"user"</c>, …).</summary>
    [SqlKey]
    public required string Kind { get; init; }

    /// <summary>The scope owner, or the empty string for a scope without one.</summary>
    [SqlKey]
    public required string Owner { get; init; }

    /// <summary>The hierarchical setting key.</summary>
    [SqlKey]
    public required string Key { get; init; }

    /// <summary>The stored value; <see langword="null"/> is a stored null.</summary>
    public string? Value { get; init; }

    /// <summary>The value's protection metadata (<see cref="SettingEntry.Protection"/>); <see langword="null"/> for plaintext.</summary>
    public string? Protection { get; init; }

    /// <summary>When the row was last written.</summary>
    public DateTimeOffset UpdatedOnUtc { get; init; }

    /// <summary>The optimistic-concurrency version: 1 on create, incremented by every write.</summary>
    public int Version { get; init; }

    /// <summary>The entry the store hands out.</summary>
    public SettingEntry ToEntry() {
        return new SettingEntry(Key, Value, Protection, UpdatedOnUtc, Version);
    }
}
