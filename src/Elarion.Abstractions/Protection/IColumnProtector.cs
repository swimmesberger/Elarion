using Elarion.Abstractions.Hosting;

namespace Elarion.Abstractions.Protection;

/// <summary>
/// Turns a plaintext into the <see cref="ProtectedValue"/> a protected column stores, and back (spec 0056, ADR-0206).
/// <c>Elarion.DataProtection</c> implements it over the application's ASP.NET Core Data Protection key ring, the one
/// secret settings use; a KMS- or vault-backed implementation implements the same contract.
/// </summary>
/// <remarks>
/// <para>
/// The <c>purpose</c> binds a payload: a value protected for one purpose does not unprotect for another. Name the column
/// and the row's key, <c>$"gateway.upstreams.secret/{upstream.Id}"</c>, so a payload copied onto another row or into
/// another column does not decrypt.
/// </para>
/// <para>
/// Implementations are thread-safe singletons and throw <see cref="ColumnProtectionException"/> for a payload they cannot
/// unprotect rather than answering anything else. A host whose composed module injects this interface refuses to start
/// when none is registered: there is no unprotected fallback.
/// </para>
/// </remarks>
[UsesCapability(ElarionCapability.ProtectedColumns)]
public interface IColumnProtector {
    /// <summary>Protects <paramref name="plaintext"/> for <paramref name="purpose"/>.</summary>
    /// <param name="purpose">What the value is: the column and the row's key.</param>
    /// <param name="plaintext">The secret.</param>
    /// <returns>The value to store; two protections of one plaintext differ.</returns>
    ProtectedValue Protect(string purpose, string plaintext);

    /// <summary>Unprotects a value <see cref="Protect"/> made for the same <paramref name="purpose"/>.</summary>
    /// <param name="purpose">The purpose it was protected for.</param>
    /// <param name="value">The stored value.</param>
    /// <returns>The plaintext, and whether to protect it again under the current key.</returns>
    /// <exception cref="ColumnProtectionException">
    /// The value was protected for another purpose, was altered, is of a scheme this protector does not handle, or its
    /// key is not in the key ring.
    /// </exception>
    ColumnUnprotectResult Unprotect(string purpose, ProtectedValue value);
}

/// <summary>The outcome of <see cref="IColumnProtector.Unprotect"/>.</summary>
/// <param name="Plaintext">The secret.</param>
/// <param name="RequiresReprotection">
/// Whether the payload is under a key that is no longer the current one (retired or revoked): protect the plaintext again
/// and store the new value.
/// </param>
public readonly record struct ColumnUnprotectResult(string Plaintext, bool RequiresReprotection) {
    /// <summary>Names the flag and hides the plaintext, which the record's generated text would print.</summary>
    public override string ToString() {
        return $"{{ Plaintext = {ProtectedValue.Placeholder}, RequiresReprotection = {RequiresReprotection} }}";
    }
}

/// <summary>
/// Thrown when a protected value cannot be unprotected, or protected. The message never contains a payload or a
/// plaintext.
/// </summary>
public sealed class ColumnProtectionException : InvalidOperationException {
    /// <summary>Creates the exception with a message.</summary>
    public ColumnProtectionException(string message) : base(message) {
    }

    /// <summary>Creates the exception with a message and the underlying cause.</summary>
    public ColumnProtectionException(string message, Exception innerException) : base(message, innerException) {
    }
}
