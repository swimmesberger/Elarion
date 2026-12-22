using Elarion.Abstractions;

namespace Elarion.Blobs;

/// <summary>
/// Which part of a blob <see cref="IBlobStore.OpenReadAsync"/> opens. The default is the whole blob.
/// </summary>
/// <example>
/// <code>
/// // The last 64 KiB of an archive, where its index is:
/// var metadata = await blobs.GetMetadataAsync(blobRef, ct);
/// await using var tail = await blobs.OpenReadAsync(
///     blobRef, new BlobReadOptions { Offset = Math.Max(0, metadata!.Size - 65_536) }, ct);
/// </code>
/// </example>
public sealed record BlobReadOptions {
    /// <summary>The whole blob.</summary>
    public static BlobReadOptions Whole { get; } = new();

    /// <summary>
    /// The number of bytes to leave out at the start; 0 by default. At or past the end of the blob, the download holds
    /// no bytes.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public long Offset {
        get;
        init {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            field = value;
        }
    }

    /// <summary>
    /// The largest number of bytes to open, or <see langword="null"/>, the default, for everything from
    /// <see cref="Offset"/> on. A length that reaches past the end is cut there.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public long? Length {
        get;
        init {
            if (value is { } length) ArgumentOutOfRangeException.ThrowIfNegative(length, nameof(value));
            field = value;
        }
    }

    /// <summary>
    /// The bytes these options open in a blob of <paramref name="size"/> bytes. Every store settles a read with it, so
    /// all of them answer alike at and past the end, for a length of zero and for an empty blob: a range within the
    /// blob, possibly without bytes, never an error.
    /// </summary>
    /// <param name="size">The size of the blob (<see cref="BlobMetadata.Size"/>).</param>
    public ByteRange Within(long size) {
        ArgumentOutOfRangeException.ThrowIfNegative(size);

        var offset = Math.Min(Offset, size);
        return new ByteRange { Offset = offset, Length = Math.Min(Length ?? long.MaxValue, size - offset) };
    }
}
