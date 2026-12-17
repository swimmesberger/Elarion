using System.Security.Cryptography;
using Elarion.Abstractions.Auditing;

namespace Elarion.Auditing.PostgreSql;

/// <summary>Configuration of the sealing of the audit trail (ADR-0229).</summary>
/// <example>
/// <code>
/// builder.Services.AddElarionAuditSealing(seals => seals
///     .SignWith("2026-12", Convert.FromBase64String(builder.Configuration["Audit:SealKey"]!)));
/// </code>
/// </example>
public sealed class AuditSealOptions {
    /// <summary>The fewest bytes a key may have: the size of the hash the seals are signed with.</summary>
    public const int MinimumKeyLength = 32;

    internal Dictionary<string, byte[]> Keys { get; } = new(StringComparer.Ordinal);

    internal string? SigningKeyId { get; private set; }

    /// <summary>How often the worker seals the records written since the last seal. Default one minute.</summary>
    /// <remarks>
    /// A record no seal covers yet can be changed or removed without a trace, so the interval is the window in which
    /// that is possible.
    /// </remarks>
    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>The most records one seal covers. Default 5000; a cycle makes seals until none is left to cover.</summary>
    public int BatchSize { get; set; } = 5000;

    /// <summary>
    /// The key new seals are signed with (HMAC-SHA-256), and its id. Take the key from the host's configuration or a
    /// secret store, never from the database the audit trail is in.
    /// </summary>
    /// <param name="keyId">The key's id, stored with each seal; at most 128 characters.</param>
    /// <param name="key">The key, at least <see cref="MinimumKeyLength"/> bytes.</param>
    /// <exception cref="ArgumentException">The id is empty or too long, the key is too short, the id already names
    /// another key, or a signing key is already set.</exception>
    public AuditSealOptions SignWith(string keyId, ReadOnlySpan<byte> key) {
        if (SigningKeyId is not null)
            throw new ArgumentException(
                $"Seals are already signed with the key '{SigningKeyId}'. Name the earlier keys with VerifyWith.",
                nameof(keyId));

        Add(keyId, key);
        SigningKeyId = keyId;
        return this;
    }

    /// <summary>
    /// A key earlier seals were signed with, so they still verify after the signing key changed. Keep every key for as
    /// long as the trail holds a seal it signed.
    /// </summary>
    /// <inheritdoc cref="SignWith" path="/param"/>
    /// <exception cref="ArgumentException">The id is empty or too long, the key is too short, or the id already names
    /// another key.</exception>
    public AuditSealOptions VerifyWith(string keyId, ReadOnlySpan<byte> key) {
        Add(keyId, key);
        return this;
    }

    private void Add(string keyId, ReadOnlySpan<byte> key) {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyId);
        if (keyId.Length > 128)
            throw new ArgumentException("A seal key's id has at most 128 characters.", nameof(keyId));
        if (key.Length < MinimumKeyLength)
            throw new ArgumentException(
                $"A seal key has at least {MinimumKeyLength} bytes; this one has {key.Length}.", nameof(key));
        if (Keys.TryGetValue(keyId, out var known) && !CryptographicOperations.FixedTimeEquals(known, key))
            throw new ArgumentException($"The id '{keyId}' already names another seal key.", nameof(keyId));

        Keys[keyId] = key.ToArray();
    }
}

/// <summary>
/// The default <see cref="IAuditSealSigner"/>: HMAC-SHA-256 over the keys of <see cref="AuditSealOptions"/>. Whoever
/// reads the database sees the seals and the key ids, and cannot make a seal without a key.
/// </summary>
internal sealed class HmacAuditSealSigner : IAuditSealSigner {
    internal const string MissingKey =
        "Sealing the audit trail needs a key: call SignWith(keyId, key) in AddElarionAuditSealing, with a key from the "
        + "host's configuration or a secret store, or register an IAuditSealSigner before it.";

    private readonly Dictionary<string, byte[]> _keys;

    public HmacAuditSealSigner(AuditSealOptions options) {
        ArgumentNullException.ThrowIfNull(options);
        KeyId = options.SigningKeyId ?? throw new InvalidOperationException(MissingKey);
        _keys = options.Keys;
    }

    /// <inheritdoc />
    public string KeyId { get; }

    /// <inheritdoc />
    public ValueTask<byte[]> SignAsync(ReadOnlyMemory<byte> content, CancellationToken cancellationToken) {
        return ValueTask.FromResult(HMACSHA256.HashData(_keys[KeyId], content.Span));
    }

    /// <inheritdoc />
    public ValueTask<bool> VerifyAsync(
        string keyId, ReadOnlyMemory<byte> content, ReadOnlyMemory<byte> signature, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(keyId);
        if (!_keys.TryGetValue(keyId, out var key)) return ValueTask.FromResult(false);

        Span<byte> expected = stackalloc byte[HMACSHA256.HashSizeInBytes];
        HMACSHA256.HashData(key, content.Span, expected);
        return ValueTask.FromResult(CryptographicOperations.FixedTimeEquals(expected, signature.Span));
    }
}
