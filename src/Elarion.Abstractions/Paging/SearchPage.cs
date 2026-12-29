namespace Elarion.Abstractions.Paging;

/// <summary>
/// A numbered page of the hits of a search: an <see cref="OffsetPage{T}"/> that also says whether its items contain what a
/// person typed or only resemble it. A type of its own, because a page nobody searched for is never similar.
/// </summary>
/// <typeparam name="T">The item type (typically a response DTO).</typeparam>
public sealed record SearchPage<T> {
    /// <summary>The hits of this page, in result order; at most <see cref="Size"/> of them.</summary>
    public required IReadOnlyList<T> Items { get; init; }

    /// <summary>The 1-based number of this page: the request's, or 1 for a request below 1.</summary>
    public required int Page { get; init; }

    /// <summary>
    /// The page size the hits were read with: the request's size clamped to the handler's maximum, or the fallback for a
    /// request below 1.
    /// </summary>
    public required int Size { get; init; }

    /// <summary>Total number of hits across all pages.</summary>
    public required int Total { get; init; }

    /// <summary>Whether a page exists after this one.</summary>
    public bool HasNext { get; init; }

    /// <summary>Whether a page exists before this one.</summary>
    public bool HasPrevious { get; init; }

    /// <summary>
    /// Whether nothing contained what was typed and the hits only resemble it. An interface says so, or a person who typed
    /// <c>Huber</c> takes <c>Gruber</c> for the client they looked for. True for all hits of the search or for none.
    /// </summary>
    public bool Similar { get; init; }

    /// <summary>
    /// Projects every hit with <paramref name="selector"/>, keeping the page's number, size, total and flags.
    /// </summary>
    /// <example>
    /// <code>
    /// return page.Map(hit =&gt; new ClientRow(hit.Id, hit.Name));
    /// </code>
    /// </example>
    public SearchPage<TResult> Map<TResult>(Func<T, TResult> selector) {
        ArgumentNullException.ThrowIfNull(selector);

        var items = new TResult[Items.Count];
        for (var i = 0; i < items.Length; i++) items[i] = selector(Items[i]);

        return WithItems(items);
    }

    /// <summary>
    /// Projects the whole list of hits at once, with one batched lookup for every row of the page instead of one per row,
    /// keeping the page's number, size, total and flags. <paramref name="selector"/> must return exactly one result per
    /// hit, in their order.
    /// </summary>
    /// <exception cref="InvalidOperationException">The selector returned a different number of items.</exception>
    public async ValueTask<SearchPage<TResult>> MapAsync<TResult>(
        Func<IReadOnlyList<T>, CancellationToken, ValueTask<IReadOnlyList<TResult>>> selector,
        CancellationToken ct = default) {
        ArgumentNullException.ThrowIfNull(selector);

        var items = await selector(Items, ct).ConfigureAwait(false);
        if (items.Count != Items.Count)
            throw new InvalidOperationException(
                $"The page selector returned {items.Count} items for a page of {Items.Count}; it must return one result per item.");

        return WithItems(items);
    }

    private SearchPage<TResult> WithItems<TResult>(IReadOnlyList<TResult> items) {
        return new SearchPage<TResult> {
            Items = items,
            Page = Page,
            Size = Size,
            Total = Total,
            HasNext = HasNext,
            HasPrevious = HasPrevious,
            Similar = Similar
        };
    }
}
