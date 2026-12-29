using Elarion.Paging;

namespace Elarion.Sql;

/// <summary>How <see cref="SqlSearchExtensions.SearchPageAsync{T}"/> searches.</summary>
public sealed record SqlSearchOptions {
    /// <summary>
    /// Whether a search that matches no record asks once more for words that resemble the typed ones: a typing error, or
    /// another form of the word. The page then says so (<c>SearchPage.Similar</c>). Words with a digit and words of fewer
    /// than four letters still match exactly.
    /// </summary>
    /// <remarks>
    /// It needs the extension <c>pg_trgm</c>, and every search fails without it. Add the extension's index on the search
    /// column with it: the second question compares every word of every row otherwise.
    /// </remarks>
    public bool SimilarWords { get; init; }

    /// <summary>The largest page the call reads; a larger request is clamped to it.</summary>
    public int MaxSize { get; init; } = PageSize.DefaultMax;
}
