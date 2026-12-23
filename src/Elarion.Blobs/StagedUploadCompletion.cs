namespace Elarion.Blobs;

/// <summary>
/// Details for completing a staged upload: the two expiry stamps completion writes, which are relative to the moment of
/// completion, and what a caller may know only now, namely the blob's place and the digest its content must have.
/// </summary>
public sealed record StagedUploadCompletion {
    /// <summary>
    /// When the completed session record may be reclaimed. A completed session must outlive the
    /// completion response so a client can still fetch the produced blob reference (for example over a
    /// tus <c>HEAD</c>); after this instant the garbage collector reaps the record.
    /// </summary>
    public required DateTimeOffset SessionExpiresAt { get; init; }

    /// <summary>
    /// When the produced <see cref="BlobLifecycleState.Pending"/> blob may be garbage collected unless
    /// an application commits it via <see cref="IBlobLifecycle.CommitAsync"/>, or <c>null</c> for no
    /// expiry (the blob is never reclaimed automatically). A committed blob has none.
    /// </summary>
    public DateTimeOffset? BlobExpiresAt { get; init; }

    /// <summary>
    /// The state of the produced blob: <see cref="BlobLifecycleState.Pending"/> by default, which an application commits
    /// with the record that refers to it. <see cref="BlobLifecycleState.Committed"/> makes it permanent at once, for a
    /// caller that completes the upload into its final place. A pending blob is refused where a committed one is stored.
    /// </summary>
    public BlobLifecycleState BlobState { get; init; } = BlobLifecycleState.Pending;

    /// <summary>
    /// The container of the produced blob, or <see langword="null"/> for the one named when the upload was created
    /// (<see cref="StagedUploadCreation.Container"/>).
    /// </summary>
    public string? Container { get; init; }

    /// <summary>
    /// The name of the produced blob, or <see langword="null"/> for the one named when the upload was created
    /// (<see cref="StagedUploadCreation.Name"/>). It may be derived from <see cref="ExpectedContentSha256"/>: the blob
    /// appears there only when the content has that digest.
    /// </summary>
    public string? Name { get; init; }

    /// <summary>
    /// The SHA-256 the received content must have, as 64 hexadecimal characters, or <see langword="null"/> to accept any.
    /// Other content fails the completion with a <see cref="BlobDigestMismatchException"/>.
    /// </summary>
    /// <exception cref="ArgumentException">The value is not 64 hexadecimal characters.</exception>
    public string? ExpectedContentSha256 {
        get;
        init => field = ContentSha256.Normalize(value, nameof(ExpectedContentSha256));
    }

    /// <summary>
    /// The place the blob gets: what this completion names, else what the upload was created with. Every store settles
    /// it here, so all of them answer alike.
    /// </summary>
    /// <param name="createdContainer">The container the upload was created with, if any.</param>
    /// <param name="createdName">The name the upload was created with, if any.</param>
    /// <exception cref="ArgumentException">Neither names a container, or neither names a name.</exception>
    public (string Container, string Name) PlaceFor(string? createdContainer, string? createdName) {
        var container = Container ?? createdContainer;
        var name = Name ?? createdName;
        ArgumentException.ThrowIfNullOrWhiteSpace(container, nameof(Container));
        ArgumentException.ThrowIfNullOrWhiteSpace(name, nameof(Name));
        return (container, name);
    }

    /// <summary>
    /// The check a store runs when an upload that is already complete is completed again: the first result answers only a
    /// completion that asks for nothing else, so a caller never takes it for the confirmation of another digest.
    /// </summary>
    /// <param name="uploadId">The upload.</param>
    /// <param name="container">The container the upload was completed into.</param>
    /// <param name="name">The name the upload was completed into.</param>
    /// <param name="contentSha256">The digest of its content, or <see langword="null"/> when the store recorded none.</param>
    /// <exception cref="StagedUploadConflictException">
    /// This completion names another place, or a digest that cannot be confirmed because none was recorded.
    /// </exception>
    /// <exception cref="BlobDigestMismatchException">This completion names another digest.</exception>
    public void EnsureRepeats(string uploadId, string container, string name, string? contentSha256) {
        if ((Container is not null && !string.Equals(Container, container, StringComparison.Ordinal))
            || (Name is not null && !string.Equals(Name, name, StringComparison.Ordinal)))
            throw new StagedUploadConflictException(
                $"Upload session '{uploadId}' is already complete, in another place than this completion names.");

        if (ExpectedContentSha256 is null) return;
        if (contentSha256 is null)
            throw new StagedUploadConflictException(
                $"Upload session '{uploadId}' was completed without a digest, so this completion cannot confirm one.");

        BlobDigestMismatchException.ThrowIfMismatch(ExpectedContentSha256, contentSha256);
    }
}
