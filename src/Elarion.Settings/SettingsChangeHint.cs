using System.Text.Json;
using System.Text.Json.Serialization;

namespace Elarion.Settings;

/// <summary>
/// How a changed setting is told to the watchers of every node (ADR-0300): a hint that names the setting and never its value.
/// </summary>
/// <remarks>
/// The stores of the framework send it. An <see cref="ISettingsStore"/> of the application's own sends it for each
/// successful write, with <see cref="Elarion.Abstractions.Coordination.ICommitHints"/> when the write is part of the unit of work:
/// <code>
/// await commitHints.SendAsync(SettingsChangeHint.Channel, SettingsChangeHint.Write(scope, key), ct);
/// </code>
/// </remarks>
public static class SettingsChangeHint {
    // Nodes of two builds read each other's texts during a deployment, so the channel and the names in the text stay.

    /// <summary>The channel of the changed settings.</summary>
    public const string Channel = "elarion_settings_changed";

    /// <summary>The text that says that <paramref name="key"/> changed in <paramref name="scope"/>.</summary>
    /// <param name="scope">The scope of the setting, never <see cref="SettingsScope.CurrentUser"/>.</param>
    /// <param name="key">The key of the setting.</param>
    public static string Write(SettingsScope scope, string key) {
        ArgumentNullException.ThrowIfNull(key);
        return JsonSerializer.Serialize(new ChangedSetting(scope.Kind, scope.Owner, key), SettingsChangeJsonContext.Default.ChangedSetting);
    }

    /// <summary>Reads what <see cref="Write"/> wrote; <see langword="false"/> for a text this build does not know.</summary>
    internal static bool TryRead(string text, out SettingsScope scope, out string key) {
        try {
            if (JsonSerializer.Deserialize(text, SettingsChangeJsonContext.Default.ChangedSetting) is { Kind.Length: > 0, Key: { } changed } read) {
                (scope, key) = (new SettingsScope(read.Kind, read.Owner), changed);
                return true;
            }
        }
        catch (JsonException) {
            // Malformed, which is the same as unknown.
        }

        (scope, key) = (default, "");
        return false;
    }
}

internal sealed record ChangedSetting(string? Kind, string? Owner, string? Key);

[JsonSerializable(typeof(ChangedSetting))]
internal sealed partial class SettingsChangeJsonContext : JsonSerializerContext;
