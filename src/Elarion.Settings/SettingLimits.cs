using System.Collections;
using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations;
using Elarion.Abstractions.Serialization;
using Elarion.Abstractions.Validation;
using Elarion.Fields;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Settings;

/// <summary>
/// The limits a setting's declaration states, checked for every writer (spec 0163, FR-018): the validation attributes of
/// the setting itself, and through the host's <see cref="IRequestValidator"/> those of the members of a record value.
/// </summary>
internal sealed class SettingLimits(IServiceProvider services) {
    /// <summary>The sentence for a setting whose record has limits that nothing in the host checks.</summary>
    public static string MissingValidator(SettingDefinition definition) {
        return $"Setting '{definition.Key}' has the limits of {definition.LimitedRecord}, and nothing in the host checks them: "
               + "reference Elarion.Validation, and declare the setting in the namespace of a module, whose registration brings "
               + "them.";
    }

    /// <summary>Whether the declaration states a limit.</summary>
    public static bool HasLimits(SettingDefinition definition) {
        return definition.Limits.Count > 0 || definition.LimitedRecord is not null;
    }

    /// <summary>
    /// What <paramref name="value"/> breaks: a message per rule by where it is, the empty path for the value itself and
    /// <c>port</c> or <c>[2].port</c> for a member. <see langword="null"/> when it keeps every limit. No message holds the value.
    /// </summary>
    public async ValueTask<Dictionary<string, string[]>?> FindBrokenAsync(
        SettingDefinition definition, object? value, CancellationToken cancellationToken) {
        Dictionary<string, string[]>? broken = null;
        if (definition.Limits.Count > 0) {
            // The constructor with a display name is the one that reflects over nothing.
            var context = new ValidationContext(value ?? definition, definition.Key, services, null) { MemberName = definition.Key };
            var messages = new List<string>();
            foreach (var limit in definition.Limits)
                if (limit.GetValidationResult(value, context) is { } result)
                    messages.Add(result.ErrorMessage ?? limit.FormatErrorMessage(definition.Key));

            if (messages.Count > 0) broken = new Dictionary<string, string[]>(StringComparer.Ordinal) { [string.Empty] = [.. messages] };
        }

        if (definition.LimitedRecord is { } record && value is not null) {
            if (services.GetService<IRequestValidator>() is not { } validator || !validator.HasMetadata(record))
                throw new InvalidOperationException(MissingValidator(definition));

            await AddMembersAsync(validator, record, value, string.Empty).ConfigureAwait(false);
        }

        return broken;

        async ValueTask AddMembersAsync(IRequestValidator validator, Type record, object item, string path) {
            if (!record.IsInstanceOfType(item)) {
                // A list of the record, or a list of such lists.
                if (item is not IEnumerable items) return;

                var index = 0;
                foreach (var entry in items) {
                    if (entry is not null) await AddMembersAsync(validator, record, entry, $"{path}[{index}]").ConfigureAwait(false);
                    index++;
                }

                return;
            }

            if (await validator.ValidateAsync(record, item, cancellationToken).ConfigureAwait(false) is not { } errors) return;

            broken ??= new Dictionary<string, string[]>(StringComparer.Ordinal);
            foreach (var (member, messages) in errors.FieldErrors) {
                var at = path.Length == 0 || member.Length == 0 || member[0] == '[' ? path + member : $"{path}.{member}";
                broken[at] = broken.TryGetValue(at, out var known) ? [.. known, .. messages] : messages;
            }
        }
    }

    /// <summary>
    /// The refusal of a value that breaks its limits or is none of the type: a message per rule under the setting's key, or the key and the member
    /// (<c>mail:smtp.port</c>).
    /// </summary>
    public static AppError Refusal(IReadOnlyList<(SettingDefinition Definition, IReadOnlyDictionary<string, string[]> Broken)> refused) {
        var fields = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var (definition, broken) in refused)
        foreach (var (path, messages) in broken)
            fields[path.Length == 0 || path[0] == '[' ? definition.Key + path : $"{definition.Key}.{path}"] = messages;

        var keys = refused.Select(static entry => $"'{entry.Definition.Key}'").Distinct(StringComparer.Ordinal).ToArray();
        return AppError.Validation(
            keys.Length == 1
                ? $"The value of setting {keys[0]} is refused."
                : $"The values of settings {string.Join(", ", keys)} are refused.",
            fields, SettingErrorCodes.InvalidValue);
    }
}

/// <summary>What a form asks for to change each setting, made once per declaration.</summary>
internal sealed class SettingFields(IElarionJsonSerialization serialization) {
    private readonly ConcurrentDictionary<SettingDefinition, ValueField> _fields = new(ReferenceEqualityComparer.Instance);

    public ValueField Of(SettingDefinition definition) {
        return _fields.GetOrAdd(definition, static (setting, json) =>
            ValueFields.Describe(setting.ValueType, json, setting.Limits, setting.IsNullable), serialization);
    }
}
