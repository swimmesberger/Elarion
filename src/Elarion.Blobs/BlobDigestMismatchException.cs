namespace Elarion.Blobs;

/// <summary>
/// Thrown when content does not have the digest the caller expects (<see cref="BlobUploadRequest.ExpectedContentSha256"/>,
/// <see cref="StagedUploadCompletion.ExpectedContentSha256"/>). Nothing was stored, and a blob already at the target is
/// as it was. A staged upload is kept: complete it with the right digest, or delete it.
/// </summary>
/// <param name="expected">The digest the caller expects.</param>
/// <param name="actual">The digest of the content.</param>
public sealed class BlobDigestMismatchException(string expected, string actual)
    : Exception($"The content has the SHA-256 {actual}, but {expected} was expected.") {
    /// <summary>The digest the caller expects, in lower-case hex.</summary>
    public string Expected { get; } = expected;

    /// <summary>The digest of the content, in lower-case hex.</summary>
    public string Actual { get; } = actual;

    /// <summary>
    /// The check every store runs before it makes content visible.
    /// </summary>
    /// <param name="expected">The digest the caller expects, or <see langword="null"/> when it expects none.</param>
    /// <param name="actual">The digest of the content, in lower-case hex.</param>
    /// <exception cref="BlobDigestMismatchException">The two differ.</exception>
    public static void ThrowIfMismatch(string? expected, string actual) {
        if (expected is not null && !string.Equals(expected, actual, StringComparison.Ordinal))
            throw new BlobDigestMismatchException(expected, actual);
    }
}
