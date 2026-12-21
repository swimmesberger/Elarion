namespace Elarion.Abstractions;

/// <summary>
/// A run of bytes inside content whose size is known: where it starts and how many bytes it holds. A range of length
/// zero holds none.
/// </summary>
/// <remarks>
/// What an opened part of a blob holds, and what a streamed file is asked to open
/// (<see cref="ElarionStreamedFile.FromRanges"/>). It always lies within the content; a request for a part, which may
/// leave the end open or reach past it, is settled into a range first.
/// </remarks>
public readonly record struct ByteRange {
    /// <summary>The number of bytes before the range.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public required long Offset {
        get;
        init {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            field = value;
        }
    }

    /// <summary>The number of bytes in the range.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public required long Length {
        get;
        init {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            field = value;
        }
    }
}
