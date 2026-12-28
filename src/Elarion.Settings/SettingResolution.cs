using System.Text.Json.Serialization;
using Elarion.Fields;

namespace Elarion.Settings;

/// <summary>The layer an effective setting value came from. Written to JSON by its member name.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SettingSource>))]
public enum SettingSource {
    /// <summary>The definition's declared default (or <c>default(T)</c> when it declares none).</summary>
    Default,

    /// <summary>A value written at runtime to the settings store.</summary>
    Store,

    /// <summary>A deployment-configuration value that pins the definition (<c>IConfiguration</c>).</summary>
    Configuration,

    /// <summary>
    /// The deployment-configuration value at the definition's fallback key, used because nothing is stored. It does
    /// not pin: a stored value replaces it.
    /// </summary>
    ConfigurationFallback
}

/// <summary>
/// The effective value of one definition in one scope, as produced by the resolver.
/// </summary>
/// <param name="Definition">The definition.</param>
/// <param name="Scope">The concrete scope that was resolved.</param>
/// <param name="Source">The layer the value came from.</param>
/// <param name="IsPinned">Whether deployment configuration pins the definition, so runtime writes are refused.</param>
/// <param name="ValueJson">
/// The effective value as canonical JSON text for <see cref="SettingSource.Store"/>,
/// <see cref="SettingSource.Configuration"/> and <see cref="SettingSource.ConfigurationFallback"/> (decrypted for
/// secrets — handle accordingly), or
/// <see langword="null"/> for <see cref="SettingSource.Default"/>: the default is read from the definition.
/// </param>
/// <param name="Version">The store entry's version when the value came from the store, otherwise <see langword="null"/>.</param>
/// <param name="RequiresReprotection">Whether the stored secret should be re-protected (plaintext or a retired key).</param>
/// <param name="IsUnreadable">
/// Whether the stored entry could not be read — a secret that cannot be unprotected, or a value that is not valid
/// for the definition's type (for example a legacy raw string in a non-JSON column). Only reported by bulk
/// resolution; a single resolution throws instead. The value then falls back to nothing and
/// <see cref="ValueJson"/> is <see langword="null"/>.
/// </param>
/// <param name="UnreadableReason">Why the entry is unreadable; never contains the stored value.</param>
/// <param name="ChangedAt">When the store entry was last written, when the value came from the store.</param>
public readonly record struct ResolvedSetting(
    SettingDefinition Definition,
    SettingsScope Scope,
    SettingSource Source,
    bool IsPinned,
    string? ValueJson,
    int? Version,
    bool RequiresReprotection = false,
    bool IsUnreadable = false,
    string? UnreadableReason = null,
    DateTimeOffset? ChangedAt = null) {
    /// <summary>Whether an effective value exists (a stored/pinned value, or a declared default).</summary>
    public bool HasValue => !IsUnreadable && (Source != SettingSource.Default || Definition.HasDefault);
}

/// <summary>
/// Describes one definition and its effective state for an admin surface. Transport-neutral: a host maps it to
/// whatever wire it exposes. The value is never present for a secret.
/// </summary>
public sealed record SettingDescription {
    /// <summary>The hierarchical key.</summary>
    public required string Key { get; init; }

    /// <summary>The module that declares the setting; <see langword="null"/> for one of the application itself.</summary>
    public string? Module { get; init; }

    /// <summary>The CLR type of the value.</summary>
    public required Type ValueType { get; init; }

    /// <summary>What a form asks for: the kind of the value, its limits, its choices and a record's members.</summary>
    public required ValueField Field { get; init; }

    /// <summary>
    /// Whether the operations of the module <c>Settings</c> may change the setting
    /// (<see cref="SettingAttribute.OperatorEditable"/>).
    /// </summary>
    public required bool IsOperatorEditable { get; init; }

    /// <summary>The scope that was described.</summary>
    public required SettingsScope Scope { get; init; }

    /// <summary>The scope kinds the definition allows.</summary>
    public required IReadOnlyList<string> AllowedScopes { get; init; }

    /// <summary>Whether the value is a secret (protected at rest, never shown).</summary>
    public required bool IsSecret { get; init; }

    /// <summary>Whether deployment configuration may pin the definition.</summary>
    public required bool IsPinnable { get; init; }

    /// <summary>Whether deployment configuration currently pins the definition (runtime writes are refused).</summary>
    public required bool IsPinned { get; init; }

    /// <summary>Whether an effective value exists.</summary>
    public required bool HasValue { get; init; }

    /// <summary>The layer the effective value comes from.</summary>
    public required SettingSource Source { get; init; }

    /// <summary>
    /// The effective value as canonical JSON text — <see langword="null"/> for a secret (always), when there is no
    /// value, or when a stored secret is unreadable.
    /// </summary>
    public string? ValueJson { get; init; }

    /// <summary>The store entry's version, usable as <c>expectedVersion</c> for an optimistic write.</summary>
    public int? Version { get; init; }

    /// <summary>When the stored value was last written; <see langword="null"/> when none is in force.</summary>
    public DateTimeOffset? ChangedAt { get; init; }

    /// <summary>
    /// The deployment-configuration key the value in force comes from (<see cref="SettingSource.Configuration"/>,
    /// <see cref="SettingSource.ConfigurationFallback"/>); otherwise <see langword="null"/>.
    /// </summary>
    public string? ConfigurationKey { get; init; }

    /// <summary>The environment variable of <see cref="ConfigurationKey"/>.</summary>
    public string? EnvironmentVariable => ConfigurationKey is { } key ? SettingChanges.EnvironmentVariableOf(key) : null;

    /// <summary>
    /// Whether the value in force breaks a limit the declaration states: it was stored before the limit, or the deployment
    /// set it. It stays in force; only a write is refused.
    /// </summary>
    public bool IsOutOfLimits { get; init; }

    /// <summary>
    /// Whether the stored entry could not be read: a secret that cannot be unprotected (for example its key ring
    /// is gone) or a value that is not valid for the definition's type. The entry is ignored by every consumer
    /// (the setting falls back to nothing) until it is rewritten or normalized — see <see cref="ISettingNormalizer"/>.
    /// </summary>
    public bool IsUnreadable { get; init; }

    /// <summary>Why the entry is unreadable; never contains the stored value.</summary>
    public string? UnreadableReason { get; init; }

    /// <summary>The definition's description, if declared.</summary>
    public string? Description { get; init; }
}

/// <summary>
/// The stable error codes of a refused settings write (ADR-0080). A handler that returns the failure of
/// <see cref="ISettingsManager.SetAsync{T}"/> or <see cref="ISettingsManager.ResetAsync"/> declares the codes it can
/// surface with <see cref="ProducesErrorAttribute"/>, typically
/// <c>[ProducesError(SettingErrorCodes.Pinned, ErrorKind.BusinessRule, typeof(SettingWriteFailure))]</c>.
/// </summary>
public static class SettingErrorCodes {
    /// <summary>Deployment configuration pins the definition, so a stored value would be ignored.</summary>
    public const string Pinned = "settings.pinned";

    /// <summary>
    /// The value breaks a limit the declaration states, or is no value of the setting's type. The error is a validation error
    /// with a message per rule, under the setting's key, or the key and the member: <c>mail:smtp.port</c>.
    /// </summary>
    public const string InvalidValue = "settings.invalid_value";

    /// <summary>The expected version did not match the stored version (a lost optimistic race).</summary>
    public const string ConcurrencyConflict = "settings.concurrency_conflict";
}

/// <summary>The data carried by the <see cref="AppError"/> of a refused settings write; the error code says why.</summary>
/// <param name="Key">The setting key.</param>
public sealed record SettingWriteFailure(string Key);

/// <summary>
/// The effective value of one setting together with where it came from, so a caller can tell "unset, so the
/// default applies" from "explicitly stored" without a nullable value type or a full describe.
/// </summary>
/// <param name="Value">The effective value (the declared default when nothing is stored or pinned).</param>
/// <param name="Source">The layer the value came from; <see cref="SettingSource.Default"/> means unset.</param>
/// <param name="Version">The store entry's version when <paramref name="Source"/> is <see cref="SettingSource.Store"/>.</param>
/// <param name="IsPinned">Whether deployment configuration pins the definition.</param>
public readonly record struct SettingValue<T>(T Value, SettingSource Source, int? Version, bool IsPinned) {
    /// <summary>
    /// Whether the value came from anywhere but the default: the store, a pinning configuration value, or the
    /// deployment's value at the fallback key (<see cref="SettingSource.ConfigurationFallback"/>). To ask whether a
    /// value is stored, use <see cref="IsStored"/>.
    /// </summary>
    public bool IsSet => Source != SettingSource.Default;

    /// <summary>
    /// Whether the effective value is a value written to the settings store (<see cref="SettingSource.Store"/>):
    /// <see langword="false"/> while the default or the fallback configuration value applies, and while deployment
    /// configuration pins the definition, even if a stored value exists underneath the pin.
    /// </summary>
    public bool IsStored => Source == SettingSource.Store;
}

/// <summary>The success value of a settings write.</summary>
/// <param name="Version">The new version of the store entry.</param>
public readonly record struct SettingWrite(int Version);
