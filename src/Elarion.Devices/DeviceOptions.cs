namespace Elarion.Devices;

/// <summary>What a host sets for its devices, on the call that registers their store.</summary>
public sealed class DeviceOptions {
    /// <summary>
    /// The default code alphabet: digits and uppercase letters without the ones that look alike (<c>0 1 I L O U</c>), so a
    /// code survives being read aloud or typed from a label.
    /// </summary>
    public const string DefaultCodeAlphabet = "23456789ABCDEFGHJKMNPQRSTVWXYZ";

    /// <summary>What a host that uses device keys without allowing them is told.</summary>
    internal const string DeviceKeysNotAllowed =
        "Device keys are not allowed on this host: set DeviceOptions.AllowDeviceKeys, for example "
        + "AddElarionPostgreSqlDevices(options => options.AllowDeviceKeys = true).";

    /// <summary>
    /// Whether devices may sign in with a symmetric key (<see cref="DeviceCredentialKind.Key"/>,
    /// <see cref="HmacChallengeVerifier"/>), for connections without TLS. Off by default. The server needs the key itself,
    /// so a durable store then needs an <c>IColumnProtector</c> to encrypt it with.
    /// </summary>
    public bool AllowDeviceKeys { get; set; }

    /// <summary>The characters a code is made of, each as likely as the other.</summary>
    public string CodeAlphabet { get; set; } = DefaultCodeAlphabet;

    /// <summary>
    /// How many characters a code has, 8 by default: about 39 bits with the default alphabet, enough for a code that works
    /// once, for minutes, behind a rate limit.
    /// </summary>
    public int CodeLength { get; set; } = 8;

    /// <summary>How long a code works, 10 minutes by default.</summary>
    public TimeSpan CodeTimeToLive { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>How many bytes a device key has, 32 by default.</summary>
    public int KeySizeBytes { get; set; } = 32;

    /// <summary>How long an entry stays in a device's history, 90 days by default.</summary>
    public TimeSpan HistoryRetention { get; set; } = TimeSpan.FromDays(90);

    internal void Validate() {
        if (HistoryRetention <= TimeSpan.Zero)
            throw new ArgumentException("HistoryRetention must be positive.", nameof(HistoryRetention));

        if (string.IsNullOrEmpty(CodeAlphabet) || CodeAlphabet.Length < 10)
            throw new ArgumentException("CodeAlphabet must contain at least 10 characters.", nameof(CodeAlphabet));

        // A character that is there twice comes twice as often, so the code has fewer bits than its length says.
        if (CodeAlphabet.Distinct().Count() != CodeAlphabet.Length)
            throw new ArgumentException("CodeAlphabet must not contain duplicate characters.", nameof(CodeAlphabet));

        // A code is normalized before it is hashed; one that changes by it could never be used.
        if (PairingCodes.Normalize(CodeAlphabet) != CodeAlphabet)
            throw new ArgumentException(
                "CodeAlphabet must be normalization-stable: uppercase characters only, no separators ('-', '.') or whitespace.",
                nameof(CodeAlphabet));

        if (CodeLength < 6) throw new ArgumentException("CodeLength must be at least 6.", nameof(CodeLength));

        if (CodeTimeToLive <= TimeSpan.Zero)
            throw new ArgumentException("CodeTimeToLive must be positive.", nameof(CodeTimeToLive));

        if (KeySizeBytes < 16) throw new ArgumentException("KeySizeBytes must be at least 16.", nameof(KeySizeBytes));
    }
}
