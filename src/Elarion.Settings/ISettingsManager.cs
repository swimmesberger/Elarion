using Elarion.Abstractions.Hosting;
using Microsoft.Extensions.Primitives;

namespace Elarion.Settings;

/// <summary>
/// The consuming API over declared settings. Every read goes <b>through the effective-value resolver</b> (default
/// &lt; store &lt; configuration pin), so code never sees a value other than the one that takes effect. Typed access
/// serializes through the canonical <c>IElarionJsonSerialization</c> options (the app's source-generated contexts,
/// no reflection), and scope-aware access resolves the per-user scope from the ambient <c>ICurrentUser</c>.
/// </summary>
/// <remarks>
/// Settings are addressed by their <see cref="SettingDefinition{T}"/>, never by a string key, so an undeclared
/// setting cannot be named at compile time; a definition that was not registered, or one used in a scope it does
/// not allow, is a programming error and throws <see cref="InvalidOperationException"/>. Runtime conditions are
/// <c>Result</c> failures: a write to a pinned definition and a lost optimistic race return an
/// <see cref="AppError"/> whose code is <see cref="SettingErrorCodes.Pinned"/> or <see cref="SettingErrorCodes.ConcurrencyConflict"/> and whose data is a <see cref="SettingWriteFailure"/>.
/// <para>
/// Scope resolution: an omitted scope means <see cref="SettingsScope.Global"/>. Passing
/// <see cref="SettingsScope.CurrentUser"/> resolves the owner from <c>ICurrentUser</c> and <b>fails closed</b>
/// (throws) when there is no authenticated user. Pass <see cref="SettingsScope.User"/> to target a specific user.
/// </para>
/// </remarks>
[UsesCapability(ElarionCapability.Settings)]
public interface ISettingsManager {
    /// <summary>Reads the effective value: the pinned configuration value, else the stored value, else the default.</summary>
    /// <exception cref="SettingProtectionException">A stored secret cannot be unprotected.</exception>
    ValueTask<T> GetAsync<T>(
        SettingDefinition<T> definition,
        SettingsScope? scope = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads the effective value together with its <see cref="SettingSource"/> and store version — the cheap way to
    /// tell "unset, defaulted" (<see cref="SettingSource.Default"/>) from "explicitly stored or pinned" without a
    /// nullable value type or a <see cref="DescribeAsync"/> call.
    /// </summary>
    /// <exception cref="SettingProtectionException">A stored secret cannot be unprotected.</exception>
    ValueTask<SettingValue<T>> GetResolvedAsync<T>(
        SettingDefinition<T> definition,
        SettingsScope? scope = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks a value against the limits the definition states, its validation attributes and those of a record's members,
    /// without writing it. Answers the refusal a write of the value would get (<see cref="SettingErrorCodes.InvalidValue"/>,
    /// with a message per rule under the setting's key), or <see langword="null"/>.
    /// </summary>
    ValueTask<AppError?> CheckAsync<T>(
        SettingDefinition<T> definition, T value, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes the value to the store (protected at rest for a secret definition). Refused with a
    /// <see cref="SettingErrorCodes.Pinned"/> failure while deployment configuration pins the definition, and with
    /// <see cref="SettingErrorCodes.InvalidValue"/> when the value breaks a limit the definition states.
    /// </summary>
    ValueTask<Result<SettingWrite>> SetAsync<T>(
        SettingDefinition<T> definition,
        T value,
        SettingsScope? scope = null,
        int? expectedVersion = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes a value given as JSON, for a caller that knows the setting only by its key, such as a settings page. The text
    /// is read as the definition's type and refused with <see cref="SettingErrorCodes.InvalidValue"/> when it is none, when
    /// it is <c>null</c> and the declared type takes none, and wherever <see cref="SetAsync{T}"/> refuses.
    /// </summary>
    ValueTask<Result<SettingWrite>> SetJsonAsync(
        SettingDefinition definition,
        string json,
        SettingsScope? scope = null,
        int? expectedVersion = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes the stored value so the setting reverts to its default. The success value is whether an entry was
    /// removed. Refused like <see cref="SetAsync{T}"/> while the definition is pinned. An <paramref name="expectedVersion"/>
    /// of 0 expects that nothing is stored.
    /// </summary>
    ValueTask<Result<bool>> ResetAsync(
        SettingDefinition definition,
        SettingsScope? scope = null,
        int? expectedVersion = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Applies several changes at once, as an admin form saves them (spec 0057). Every change is checked first: a
    /// <see cref="SettingChanges.Set{T}"/> of a definition pinned in the scope to the same value (under the equality
    /// of its type) is skipped; a set to another value, or a <see cref="SettingChanges.Reset{T}"/>, of a pinned
    /// definition refuses the whole change, writing nothing, with one <see cref="SettingErrorCodes.Pinned"/> failure
    /// that names every such key and its environment variable (data: <see cref="SettingChangesFailure"/>). Values that break
    /// a limit refuse the whole change too, with one <see cref="SettingErrorCodes.InvalidValue"/> failure. Otherwise
    /// the changes are written in order through <see cref="SetAsync{T}"/> and <see cref="ResetAsync"/>, unconditionally.
    /// </summary>
    ValueTask<Result<SettingChangesApplied>> ApplyAsync(
        SettingChanges changes,
        SettingsScope? scope = null,
        CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(changes);
        return changes.ApplyAsync(this, scope, cancellationToken);
    }

    /// <summary>
    /// Describes every registered definition that allows the scope (optionally under a key prefix): its effective
    /// source, whether it is pinned, and — except for secrets — its value. Intended for an admin UI.
    /// </summary>
    ValueTask<IReadOnlyList<SettingDescription>> DescribeAsync(
        SettingsScope? scope = null,
        string? keyPrefix = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns a change token that fires when the definition's effective value may have changed: a store change in
    /// the scope, or — for a pinnable global definition — a configuration reload.
    /// </summary>
    IChangeToken Watch(SettingDefinition definition, SettingsScope? scope = null);

    /// <summary>Returns a change token that fires when settings change under the given prefix and scope.</summary>
    IChangeToken Watch(string? keyPrefix = null, SettingsScope? scope = null);
}
