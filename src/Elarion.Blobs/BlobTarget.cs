namespace Elarion.Blobs;

/// <summary>
/// Where <see cref="IBlobStore.CopyAsync"/> and <see cref="IBlobStore.MoveAsync"/> put a blob, and the lifecycle and the
/// owner it has there.
/// </summary>
/// <remarks>
/// The content, its type, its size and its recorded hash come from the source. The state, the expiry and the owner do
/// not: they are those stated here, with the defaults of <see cref="BlobUploadRequest"/>. So a pending upload that is
/// copied or moved to its final place is committed there, and nobody gets rights on the new blob whom the caller did not
/// name.
/// </remarks>
public sealed record BlobTarget {
    /// <summary>The container of the new blob.</summary>
    public required string Container { get; init; }

    /// <summary>The name of the new blob within the container. A blob of that name is replaced, as a save replaces it.</summary>
    public required string Name { get; init; }

    /// <summary>
    /// The lifecycle state of the new blob; <see cref="BlobLifecycleState.Committed"/> by default. A
    /// <see cref="BlobLifecycleState.Pending"/> one is refused where a committed blob is stored.
    /// </summary>
    public BlobLifecycleState InitialState { get; init; } = BlobLifecycleState.Committed;

    /// <summary>
    /// When a <see cref="BlobLifecycleState.Pending"/> blob may be garbage collected, or <see langword="null"/> for no
    /// expiry. A committed blob has none.
    /// </summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>
    /// The id of the principal that owns the new blob, or <see langword="null"/> when it is unowned. The source's owner
    /// is not carried over; name it here to keep it.
    /// </summary>
    public string? OwnerId { get; init; }
}
