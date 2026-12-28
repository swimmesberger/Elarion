using System.Security.Cryptography;
using System.Xml.Linq;

namespace Elarion.DataProtection.PostgreSql;

/// <summary>What became of an entry when the host tried to open it.</summary>
internal enum KeyRingEntryState {
    /// <summary>Every copy under a held master key opened.</summary>
    Opens,

    /// <summary>The entry has no copy under a held master key.</summary>
    OtherMasterKey,

    /// <summary>A copy that names a held master key does not open: it was changed, or copied from another entry.</summary>
    Changed,

    /// <summary>A copy is in a version of the encrypted form this build does not know.</summary>
    NewerVersion
}

/// <summary>An entry of the key ring with its copies.</summary>
internal sealed class OpenedKeyRingEntry {
    public required string Name { get; init; }

    public required KeyRingEntryState State { get; init; }

    /// <summary>The master key ids the entry has a copy under, held or not.</summary>
    public required IReadOnlyList<string> MasterKeyIds { get; init; }

    public required DateTimeOffset StoredAt { get; init; }

    /// <summary>The decrypted element; <see langword="null"/> when the entry does not open.</summary>
    public XElement? Element { get; init; }
}

/// <summary>
/// The rows of the key ring, opened with the master keys of a host. An entry counts as opened only when every copy under a
/// held master key opens, so a damaged copy shows before the other one is deleted.
/// </summary>
internal sealed class OpenedKeyRing {
    private OpenedKeyRing(IReadOnlyList<OpenedKeyRingEntry> entries, IReadOnlyList<string> applicationNames, MasterKeys keys) {
        Entries = entries;
        ApplicationNames = applicationNames;
        Keys = keys;
    }

    public IReadOnlyList<OpenedKeyRingEntry> Entries { get; }

    /// <summary>The application names the entries were stored with: one, or none while the key ring is empty.</summary>
    public IReadOnlyList<string> ApplicationNames { get; }

    public MasterKeys Keys { get; }

    public IEnumerable<XElement> Elements => Entries.Select(static entry => entry.Element).OfType<XElement>();

    /// <summary>Whether an entry has no copy under one of the held master keys yet.</summary>
    public bool LacksCopies => Entries.Any(entry => Keys.Held.Any(key => !entry.MasterKeyIds.Contains(key.Id)));

    public static OpenedKeyRing Open(IReadOnlyList<KeyRingRow> rows, MasterKeys keys) {
        var entries = rows.GroupBy(static row => row.Name, StringComparer.Ordinal)
            .Select(copies => OpenEntry(copies.Key, copies.ToList(), keys))
            .ToList();
        return new OpenedKeyRing(entries, rows.Select(static row => row.ApplicationName).Distinct(StringComparer.Ordinal).ToList(), keys);
    }

    private static OpenedKeyRingEntry OpenEntry(string name, List<KeyRingRow> copies, MasterKeys keys) {
        var state = KeyRingEntryState.OtherMasterKey;
        XElement? element = null;
        if (copies.Any(static copy => !KeyRingCipher.KnowsVersion(copy.Payload))) {
            state = KeyRingEntryState.NewerVersion;
        }
        else {
            foreach (var key in keys.Held) {
                if (copies.Find(copy => copy.MasterKeyId == key.Id) is not { } copy) continue;

                if (KeyRingCipher.Decrypt(key, name, copy.ApplicationName, copy.Payload) is not { } plaintext) {
                    state = KeyRingEntryState.Changed;
                    element = null;
                    break;
                }

                state = KeyRingEntryState.Opens;
                element ??= KeyRingElement.FromBytes(plaintext);
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }

        return new OpenedKeyRingEntry {
            Name = name,
            State = state,
            MasterKeyIds = copies.Select(static copy => copy.MasterKeyId).ToList(),
            StoredAt = copies.Min(static copy => copy.StoredAt),
            Element = element
        };
    }

    /// <summary>
    /// The reason this host must not use the key ring under <paramref name="applicationName"/>, or <see langword="null"/>. It
    /// names entries and ids only.
    /// </summary>
    public string? Refusal(string applicationName) {
        if (Names(KeyRingEntryState.NewerVersion) is { } newer)
            return $"A newer version of Elarion wrote the key ring in the database ({newer}), and this one does not know its form. "
                   + "Run the version that wrote it, or a later one.";

        if (Names(KeyRingEntryState.OtherMasterKey) is { } other) {
            var ids = Entries.Where(static entry => entry.State == KeyRingEntryState.OtherMasterKey)
                .SelectMany(static entry => entry.MasterKeyIds).Distinct(StringComparer.Ordinal);
            return $"The key ring in the database does not open with this host's master key: {other} is encrypted under master key "
                   + $"{string.Join(", ", ids)}, and this host holds {Keys.Ids}. Set the master key with that id as "
                   + $"{MasterKeys.MasterKeySetting}. Nothing was changed.";
        }

        if (Names(KeyRingEntryState.Changed) is { } changed)
            return $"The key ring in the database holds an entry that was changed, or copied from another place, after it was written: "
                   + $"{changed}. The host's master key ({Keys.Ids}) is the one it names, and it does not open. Restore the rows of "
                   + "elarion_key_ring from a backup. Nothing was changed.";

        return ApplicationNames.FirstOrDefault(name => !string.Equals(name, applicationName, StringComparison.Ordinal)) is { } recorded
            ? $"The key ring in the database belongs to the application name \"{recorded}\", and this host runs as "
              + $"\"{applicationName}\", under which nothing that was protected before opens. Set the name: "
              + $"builder.Services.AddDataProtection().SetApplicationName(\"{Escape(recorded)}\"). Nothing was changed."
            : null;
    }

    /// <summary>Refuses a key ring this host must not use.</summary>
    /// <exception cref="KeyRingException">An entry does not open, or the application name is another.</exception>
    public OpenedKeyRing ThrowUnlessUsable(string applicationName) {
        return Refusal(applicationName) is { } refusal ? throw new KeyRingException(KeyRingFailure.Unreadable, refusal) : this;
    }

    /// <summary>A name as a C# string literal holds it: a content root on Windows has backslashes.</summary>
    public static string Escape(string name) {
        return name.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
    }

    // The first few names; a master key that does not fit concerns all of them.
    private string? Names(KeyRingEntryState state) {
        const int shown = 3;
        var names = Entries.Where(entry => entry.State == state).Select(static entry => entry.Name).ToList();
        if (names.Count == 0) return null;

        var first = string.Join(", ", names.Take(shown));
        return names.Count > shown ? $"{first} and {names.Count - shown} more" : first;
    }
}
