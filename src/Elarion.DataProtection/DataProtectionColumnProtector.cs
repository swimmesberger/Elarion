using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Elarion.Abstractions.Protection;
using Microsoft.AspNetCore.DataProtection;

namespace Elarion.DataProtection;

/// <summary>
/// <see cref="IColumnProtector"/> over ASP.NET Core Data Protection (spec 0056, ADR-0206): each purpose gets its own
/// protector under <see cref="RootPurpose"/>, so a payload only decrypts for the purpose it was written for, and never
/// as a secret setting (whose protector uses another root). The stored text is <see cref="SchemeId"/>, <c>:</c> and the
/// URL-safe base64 of the ciphertext, which carries its key's id.
/// </summary>
/// <remarks>
/// It uses the application's <see cref="IDataProtectionProvider"/>, the key ring secret settings use. Data Protection
/// rotates keys and keeps the retired ones for decryption; a payload under a retired or revoked key still unprotects and
/// reports <see cref="ColumnUnprotectResult.RequiresReprotection"/>, so the application writes it back under the current
/// key. Persist and share the key ring: a lost key ring makes every protected column unreadable.
/// </remarks>
public sealed class DataProtectionColumnProtector(IDataProtectionProvider provider) : IColumnProtector {
    /// <summary>The root purpose every column purpose is nested under; versioned so the scheme can change.</summary>
    public const string RootPurpose = "Elarion.Columns.v1";

    /// <summary>The scheme the stored text starts with.</summary>
    public const string SchemeId = "aspnet-dp.v1";

    private readonly IDataProtector _root = provider.CreateProtector(RootPurpose);

    /// <inheritdoc />
    public ProtectedValue Protect(string purpose, string plaintext) {
        ArgumentException.ThrowIfNullOrEmpty(purpose);
        ArgumentNullException.ThrowIfNull(plaintext);

        try {
            var ciphertext = _root.CreateProtector(purpose).Protect(Encoding.UTF8.GetBytes(plaintext));
            return ProtectedValue.FromStored(SchemeId + ProtectedValue.SchemeSeparator + Base64Url.EncodeToString(ciphertext));
        }
        catch (CryptographicException ex) {
            throw new ColumnProtectionException("A value could not be protected: the Data Protection key ring failed.", ex);
        }
    }

    /// <inheritdoc />
    public ColumnUnprotectResult Unprotect(string purpose, ProtectedValue value) {
        ArgumentException.ThrowIfNullOrEmpty(purpose);
        ArgumentNullException.ThrowIfNull(value);

        if (!string.Equals(value.Scheme, SchemeId, StringComparison.Ordinal))
            throw new ColumnProtectionException(
                $"A protected value of scheme '{value.Scheme}' cannot be unprotected by Data Protection ({SchemeId}).");

        try {
            var ciphertext = Base64Url.DecodeFromChars(value.Stored.AsSpan(SchemeId.Length + 1));
            var protector = _root.CreateProtector(purpose);

            // IPersistedDataProtector reports a retired or revoked key; revocation is tolerated on read so the value
            // stays readable until the application protects it again, as a secret setting does.
            if (protector is IPersistedDataProtector persisted) {
                var plain = persisted.DangerousUnprotect(ciphertext, true, out var requiresMigration, out var wasRevoked);
                return new ColumnUnprotectResult(Encoding.UTF8.GetString(plain), requiresMigration || wasRevoked);
            }

            return new ColumnUnprotectResult(Encoding.UTF8.GetString(protector.Unprotect(ciphertext)), false);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException) {
            throw new ColumnProtectionException(
                "A protected value could not be unprotected: it was protected for another purpose, was altered, or its "
                + "key is not in the key ring.", ex);
        }
    }
}
