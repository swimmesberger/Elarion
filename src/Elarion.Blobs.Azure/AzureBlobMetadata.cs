using System.Globalization;
using System.Text;

namespace Elarion.Blobs.Azure;

/// <summary>
/// The blob-metadata vocabulary shared by <see cref="AzureBlobStore"/> and
/// <see cref="AzureStagedUploadStore"/> — lifecycle state and expiry on stored blobs, session state on
/// staging append blobs. Free-form values (names, owner ids, transport metadata) are Base64-encoded
/// because Azure metadata values must be ASCII header values.
/// </summary>
internal static class AzureBlobMetadata {
    // Stored-blob lifecycle keys.
    public const string StateKey = "elarion_state";
    public const string PendingState = "pending";
    public const string CommittedState = "committed";
    public const string ExpiresAtKey = "elarion_expires_at";
    public const string OwnerKey = "elarion_owner";

    // The SHA-256 of the content, lower-case hex (ASCII already, so stored as is).
    public const string ContentSha256Key = "elarion_content_sha256";

    // Staging-session keys.
    public const string ContainerKey = "elarion_container";
    public const string NameKey = "elarion_name";
    public const string LengthKey = "elarion_length";
    public const string TransportMetadataKey = "elarion_metadata";
    public const string BlobRefKey = "elarion_blob_ref";
    public const string FinalOffsetKey = "elarion_final_offset";

    public static string Encode(string value) {
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
    }

    public static string? Decode(IDictionary<string, string> metadata, string key) {
        return metadata.TryGetValue(key, out var encoded)
            ? Encoding.UTF8.GetString(Convert.FromBase64String(encoded))
            : null;
    }

    public static string FormatInstant(DateTimeOffset instant) {
        return instant.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
    }

    public static DateTimeOffset? ParseInstant(IDictionary<string, string> metadata, string key) {
        return metadata.TryGetValue(key, out var value)
               && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
                   DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var instant)
            ? instant
            : null;
    }

    public static long? ParseLong(IDictionary<string, string> metadata, string key) {
        return metadata.TryGetValue(key, out var value)
               && long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    public static string FormatLong(long value) {
        return value.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>The metadata of a stored blob with this lifecycle, owner and, when it is known, hash.</summary>
    public static Dictionary<string, string> OfBlob(
        BlobLifecycleState state,
        DateTimeOffset? expiresAt,
        string? ownerId,
        string? contentSha256) {
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal) {
            [StateKey] = state == BlobLifecycleState.Pending ? PendingState : CommittedState
        };
        // Expiry is only retained for pending blobs so a committed blob is never accidentally reclaimed.
        if (state == BlobLifecycleState.Pending && expiresAt is { } expiry)
            metadata[ExpiresAtKey] = FormatInstant(expiry);
        if (ownerId is not null) metadata[OwnerKey] = Encode(ownerId);
        if (contentSha256 is not null) metadata[ContentSha256Key] = contentSha256;

        return metadata;
    }

    public static string? ContentSha256Of(IDictionary<string, string> metadata) {
        return metadata.TryGetValue(ContentSha256Key, out var value) ? value : null;
    }

    public static bool IsPending(IDictionary<string, string> metadata) {
        return metadata.TryGetValue(StateKey, out var state)
               && string.Equals(state, PendingState, StringComparison.Ordinal);
    }
}
