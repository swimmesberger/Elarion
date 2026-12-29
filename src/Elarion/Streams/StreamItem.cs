namespace Elarion.Streams;

/// <summary>
/// One element of a <see cref="StreamHub{T}"/> with its hub-assigned position. Sequences are contiguous
/// per hub (starting at 1), so a consumer detects loss — an overflow drop or a resume gap that outran the
/// replay ring — as a jump in <see cref="Sequence"/> instead of a silent hole. Another <see cref="StreamPosition.Hub"/>
/// than before means that the stream is another one, of another node or a restarted process.
/// </summary>
/// <typeparam name="T">The element type.</typeparam>
/// <param name="Position">The position the hub gave this element.</param>
/// <param name="Value">The element.</param>
public readonly record struct StreamItem<T>(StreamPosition Position, T Value) {
    /// <summary>The number of this element in its hub, strictly increasing.</summary>
    public long Sequence => Position.Sequence;
}
