namespace Elarion.Settings;

/// <summary>
/// The changes an admin operation makes to several settings at once, applied with
/// <see cref="ISettingsManager.ApplyAsync"/> (spec 0057): a pinned setting the changes leave as it is is skipped, a
/// pinned setting they would change refuses them all before anything is written, and every other change is written in
/// the order it was added.
/// </summary>
/// <example>
/// <code>
/// var applied = await settings.ApplyAsync(new SettingChanges()
///     .Set(AppSettings.Title, command.Title)
///     .Set(AppSettings.PageSize, command.PageSize)
///     .Reset(AppSettings.Banner), cancellationToken: ct);
/// if (!applied.IsSuccess) return applied.Error;   // settings.pinned, naming the keys and environment variables
/// </code>
/// </example>
public sealed class SettingChanges {
    private readonly List<Change> _changes = [];

    /// <summary>How many changes were added.</summary>
    public int Count => _changes.Count;

    /// <summary>Sets <paramref name="definition"/> to <paramref name="value"/>.</summary>
    public SettingChanges Set<T>(SettingDefinition<T> definition, T value) {
        ArgumentNullException.ThrowIfNull(definition);
        _changes.Add(new Change<T>(definition, value, IsReset: false));
        return this;
    }

    /// <summary>Removes the stored value of <paramref name="definition"/>, so it reverts to its default.</summary>
    public SettingChanges Reset<T>(SettingDefinition<T> definition) {
        ArgumentNullException.ThrowIfNull(definition);
        _changes.Add(new Change<T>(definition, default!, IsReset: true));
        return this;
    }

    internal async ValueTask<Result<SettingChangesApplied>> ApplyAsync(
        ISettingsManager settings, SettingsScope? scope, CancellationToken cancellationToken) {
        // Every change is checked before any is written, so a refused form writes nothing.
        var refused = new List<SettingDefinition>();
        var invalid = new List<AppError>();
        var unchanged = new HashSet<Change>(ReferenceEqualityComparer.Instance);
        foreach (var change in _changes) {
            switch (await change.CheckAsync(settings, scope, cancellationToken)) {
                case Verdict.Refused:
                    if (!refused.Contains(change.Definition)) refused.Add(change.Definition);
                    break;
                case Verdict.Unchanged:
                    unchanged.Add(change);
                    break;
                case Verdict.Write when await change.CheckLimitsAsync(settings, cancellationToken) is { } broken:
                    invalid.Add(broken);
                    break;
            }
        }

        if (refused.Count > 0) return PinnedError(refused);
        if (invalid.Count > 0) return Together(invalid);

        var written = new List<string>();
        foreach (var change in _changes) {
            if (unchanged.Contains(change)) continue;

            if (await change.WriteAsync(settings, scope, cancellationToken) is { } error) return error;

            written.Add(change.Definition.Key);
        }

        return new SettingChangesApplied(
            [.. written.Distinct(StringComparer.Ordinal)],
            [.. unchanged.Select(static c => c.Definition.Key).Distinct(StringComparer.Ordinal)
                .Where(key => !written.Contains(key, StringComparer.Ordinal))]);
    }

    /// <summary>The environment variable that sets a key in the .NET environment-variable configuration provider.</summary>
    public static string EnvironmentVariableOf(string key) {
        ArgumentNullException.ThrowIfNull(key);
        return key.Replace(":", "__", StringComparison.Ordinal);
    }

    private static AppError PinnedError(IReadOnlyList<SettingDefinition> pinned) {
        var named = string.Join(", ", pinned.Select(static d => $"'{d.Key}' ({EnvironmentVariableOf(d.Key)})"));
        var noun = pinned.Count == 1 ? "Setting" : "Settings";
        return AppError.Create(
            ErrorKind.BusinessRule,
            $"{noun} {named} {(pinned.Count == 1 ? "is" : "are")} pinned by deployment configuration and cannot be "
            + "changed at runtime; remove the value from the deployment configuration to change it here.",
            SettingErrorCodes.Pinned,
            new SettingChangesFailure([.. pinned.Select(static d => d.Key)]));
    }

    // One failure with every value that breaks a limit, so a form can mark them all.
    private static AppError Together(IReadOnlyList<AppError> invalid) {
        if (invalid.Count == 1) return invalid[0];

        var fields = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var error in invalid)
            if (error.Data is ValidationErrorData { FieldErrors: { } broken })
                foreach (var (field, messages) in broken)
                    fields[field] = messages;

        return AppError.Validation(string.Join(" ", invalid.Select(static error => error.Message)), fields, SettingErrorCodes.InvalidValue);
    }

    private enum Verdict { Write, Unchanged, Refused }

    private abstract class Change {
        public abstract SettingDefinition Definition { get; }

        public abstract ValueTask<Verdict> CheckAsync(
            ISettingsManager settings, SettingsScope? scope, CancellationToken cancellationToken);

        public abstract ValueTask<AppError?> CheckLimitsAsync(ISettingsManager settings, CancellationToken cancellationToken);

        public abstract ValueTask<AppError?> WriteAsync(
            ISettingsManager settings, SettingsScope? scope, CancellationToken cancellationToken);
    }

    private sealed class Change<T>(SettingDefinition<T> definition, T value, bool IsReset) : Change {
        public override SettingDefinition Definition => definition;

        public override async ValueTask<Verdict> CheckAsync(
            ISettingsManager settings, SettingsScope? scope, CancellationToken cancellationToken) {
            var current = await settings.GetResolvedAsync(definition, scope, cancellationToken);
            if (current.Source != SettingSource.Configuration) return Verdict.Write;

            return !IsReset && EqualityComparer<T>.Default.Equals(current.Value, value) ? Verdict.Unchanged : Verdict.Refused;
        }

        public override ValueTask<AppError?> CheckLimitsAsync(ISettingsManager settings, CancellationToken cancellationToken) {
            return IsReset ? ValueTask.FromResult<AppError?>(null) : settings.CheckAsync(definition, value, cancellationToken);
        }

        public override async ValueTask<AppError?> WriteAsync(
            ISettingsManager settings, SettingsScope? scope, CancellationToken cancellationToken) {
            if (IsReset) {
                var reset = await settings.ResetAsync(definition, scope, cancellationToken: cancellationToken);
                return reset.IsSuccess ? null : reset.Error;
            }

            var set = await settings.SetAsync(definition, value, scope, cancellationToken: cancellationToken);
            return set.IsSuccess ? null : set.Error;
        }
    }
}

/// <summary>What <see cref="ISettingsManager.ApplyAsync"/> did.</summary>
/// <param name="Written">The keys written (set or reset), in the order of the changes.</param>
/// <param name="Unchanged">The keys skipped because deployment configuration pins them to the value asked for.</param>
public sealed record SettingChangesApplied(IReadOnlyList<string> Written, IReadOnlyList<string> Unchanged);

/// <summary>The data of the <see cref="SettingErrorCodes.Pinned"/> failure of <see cref="ISettingsManager.ApplyAsync"/>.</summary>
/// <param name="Keys">Every pinned key the changes would have changed.</param>
public sealed record SettingChangesFailure(IReadOnlyList<string> Keys);
