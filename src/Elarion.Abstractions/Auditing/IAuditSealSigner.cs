namespace Elarion.Abstractions.Auditing;

/// <summary>
/// Signs the seals of a sealed audit trail and verifies them (ADR-0229). The key it signs with never rests in the
/// database the audit trail is in: whoever can write that database must not be able to sign a seal. The default in
/// <c>Elarion.Auditing.PostgreSql</c> is an HMAC over keys the host configures; register an implementation of your
/// own, before the sealing, to sign in a key management service or a hardware module.
/// </summary>
/// <remarks>
/// An implementation is a singleton and is called from a background worker and from verification, possibly at once.
/// A signature scheme with a public key works as well as a keyed hash: <see cref="VerifyAsync"/> decides.
/// </remarks>
public interface IAuditSealSigner {
    /// <summary>
    /// The id of the key new seals are signed with, at most 128 characters. It is stored with each seal, in the
    /// clear, so that a seal signed with a key since retired still verifies.
    /// </summary>
    string KeyId { get; }

    /// <summary>Signs <paramref name="content"/> with the key <see cref="KeyId"/> names.</summary>
    ValueTask<byte[]> SignAsync(ReadOnlyMemory<byte> content, CancellationToken cancellationToken);

    /// <summary>
    /// Whether <paramref name="signature"/> is the signature of <paramref name="content"/> under the key
    /// <paramref name="keyId"/> names. A key this signer does not know answers <see langword="false"/>.
    /// </summary>
    ValueTask<bool> VerifyAsync(
        string keyId, ReadOnlyMemory<byte> content, ReadOnlyMemory<byte> signature, CancellationToken cancellationToken);
}
