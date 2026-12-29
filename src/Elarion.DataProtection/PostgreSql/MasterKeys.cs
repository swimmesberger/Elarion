namespace Elarion.DataProtection.PostgreSql;

/// <summary>The master keys a host holds: the current one and, while it is being changed, the previous one.</summary>
internal sealed class MasterKeys {
    public const string MasterKeySetting = KeyRingOptions.SectionName + ":" + nameof(KeyRingOptions.MasterKey);
    public const string PreviousMasterKeySetting = KeyRingOptions.SectionName + ":" + nameof(KeyRingOptions.PreviousMasterKey);

    private MasterKeys(MasterKey current, MasterKey? previous) {
        Current = current;
        Held = previous is null ? [current] : [current, previous];
    }

    public MasterKey Current { get; }

    /// <summary>The current master key, then the previous one.</summary>
    public IReadOnlyList<MasterKey> Held { get; }

    /// <summary>The ids of the held master keys, for messages.</summary>
    public string Ids => string.Join(" and ", Held.Select(static key => key.Id));

    /// <summary>Whether neither master key is configured, which leaves the key ring on the machine in Development.</summary>
    public static bool AreMissing(KeyRingOptions options) {
        return string.IsNullOrWhiteSpace(options.MasterKey) && string.IsNullOrWhiteSpace(options.PreviousMasterKey);
    }

    /// <summary>Reads the configured master keys.</summary>
    /// <exception cref="KeyRingException">One is missing, is no master key, is damaged, or both are the same.</exception>
    public static MasterKeys Read(KeyRingOptions options) {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.MasterKey))
            throw new KeyRingException(KeyRingFailure.Configuration,
                $"The key ring in the database needs its master key: {MasterKeySetting} is not set (as an environment variable "
                + $"{MasterKeySetting.Replace(":", "__", StringComparison.Ordinal)}). For a new application, make one with the "
                + "application's command 'key-ring new-master-key' and keep it in a password manager; for a restored database, set "
                + "the master key it ran with.");

        var current = MasterKey.Parse(options.MasterKey, MasterKeySetting);
        if (string.IsNullOrWhiteSpace(options.PreviousMasterKey)) return new MasterKeys(current, null);

        var previous = MasterKey.Parse(options.PreviousMasterKey, PreviousMasterKeySetting);
        return previous.Id != current.Id
            ? new MasterKeys(current, previous)
            : throw new KeyRingException(KeyRingFailure.Configuration,
                $"{MasterKeySetting} and {PreviousMasterKeySetting} hold the same master key ({current.Id}). To change the master "
                + $"key, set the new one as {MasterKeySetting} and the old one as {PreviousMasterKeySetting}; otherwise leave the "
                + "previous one out.");
    }

    /// <summary>The held master key with <paramref name="id"/>, if any.</summary>
    public MasterKey? Find(string id) {
        return Held.FirstOrDefault(key => string.Equals(key.Id, id, StringComparison.Ordinal));
    }
}
