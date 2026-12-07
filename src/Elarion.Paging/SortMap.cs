using System.Linq.Expressions;

namespace Elarion.Paging;

/// <summary>
/// An AOT-safe, immutable whitelist mapping offset-pagination sort keys to typed key selectors. Each
/// key is bound to a strongly-typed <c>OrderBy</c>/<c>OrderByDescending</c> expression, so sorting
/// never uses dynamic LINQ or reflection and clients can only sort by the columns the handler allows.
/// </summary>
/// <remarks>
/// A sort map is a fixed whitelist that does not depend on the request, so build it once with
/// <see cref="CreateBuilder{TKey}(string, Expression{Func{T, TKey}}, SortDirection)"/> and reuse the result (for
/// example in a <c>static readonly</c> field). The built map is immutable, so <see cref="Apply"/> is safe to call
/// concurrently from multiple requests. The keys, the level cap and <see cref="SortKeySet.Validate"/> come from
/// <see cref="SortKeySet"/>, which the SQL tier's sort map shares.
/// </remarks>
/// <typeparam name="T">The entity type being sorted.</typeparam>
/// <example>
/// <code>
/// private static readonly SortMap&lt;Client&gt; Sort = SortMap&lt;Client&gt;
///     .CreateBuilder("createdAt", c =&gt; c.CreatedAt, SortDirection.Descending)   // the default sort
///     .ThenBy(c =&gt; c.Id, SortDirection.Descending)                             // stable tiebreaker
///     .Add("name", c =&gt; c.Name)
///     .ThenBy(c =&gt; c.Id)
///     .Build();
/// // request.Sort == "name" sorts by Name then Id; "-createdAt"/"+createdAt" flip the primary column;
/// // "+city,-name" sorts by City, then Name descending, then Id (the last key's tiebreaker).
/// </code>
/// </example>
public sealed class SortMap<T> : SortKeySet {
    // Aligned with Keys: the entry of the key at the same position.
    private readonly SortEntry<T>[] _entries;

    internal SortMap(SortEntry<T>[] entries, IReadOnlyList<SortKey> keys, int maxLevels)
        : base(keys, maxLevels) {
        _entries = entries;
    }

    /// <summary>
    /// Starts building a sort map whose first entry is the default sort, applied when the request
    /// specifies no key or a key that is not whitelisted. Chain <see cref="SortMapBuilder{T}.ThenBy{TKey}"/>
    /// to add tiebreakers and <see cref="SortMapBuilder{T}.Add{TKey}"/> for each additional allowed key,
    /// then call <see cref="SortMapBuilder{T}.Build"/>.
    /// </summary>
    /// <typeparam name="TKey">The type of the sort key.</typeparam>
    /// <param name="key">The default sort key, as clients reference it.</param>
    /// <param name="selector">The primary key selector for the default sort.</param>
    /// <param name="direction">The default direction for the primary column.</param>
    public static SortMapBuilder<T> CreateBuilder<TKey>(
        string key, Expression<Func<T, TKey>> selector, SortDirection direction = SortDirection.Ascending) {
        return new SortMapBuilder<T>(key).Add(key, selector, direction);
    }

    /// <summary>
    /// Applies the sort named by <paramref name="sort"/>, falling back to the default key when the sort is
    /// blank or not allowed. The sort is one key or a comma-separated list of keys (<c>+city,-name</c>), each
    /// <c>key</c>, <c>+key</c> (ascending) or <c>-key</c> (descending); a <b>bare</b> key applies the key's declared
    /// direction — which is descending for a key declared <see cref="SortDirection.Descending"/>, so a client
    /// asking for ascending must send <c>+key</c>. The keys order from left to right (<c>OrderBy</c>, then
    /// <c>ThenBy</c>), and the declared tiebreakers of the <b>last</b> key follow in their fixed direction, so the
    /// order stays stable. A single key keeps its own tiebreakers, as before.
    /// </summary>
    /// <remarks>
    /// The silent fallback suits a list that must always render. Check the sort with
    /// <see cref="SortKeySet.Validate"/> first when an unknown key is a client bug that should be reported rather
    /// than masked. A sort is not allowed when a key is unknown or repeated, or when it combines more than
    /// <see cref="SortKeySet.MaxLevels"/> keys.
    /// </remarks>
    public IOrderedQueryable<T> Apply(IQueryable<T> source, string? sort) {
        ArgumentNullException.ThrowIfNull(source);

        if (ParseLevels(sort, out var levels) is not null || levels is null)
            return _entries[DefaultIndex].Apply(source, null);
        if (levels.Length == 1) return _entries[levels[0].Index].Apply(source, levels[0].Descending);

        var first = _entries[levels[0].Index];
        var ordered = first.OrderBy(source, levels[0].Descending ?? first.DeclaredDescending);
        for (var i = 1; i < levels.Length; i++) {
            var entry = _entries[levels[i].Index];
            ordered = entry.ThenBy(ordered, levels[i].Descending ?? entry.DeclaredDescending);
        }

        return _entries[levels[^1].Index].ApplyTiebreakers(ordered);
    }
}

/// <summary>One key of a built <see cref="SortMap{T}"/>: its primary column as an OrderBy and a ThenBy, and its tiebreakers.</summary>
internal sealed class SortEntry<T>(
    Func<IQueryable<T>, bool, IOrderedQueryable<T>> orderBy,
    Func<IOrderedQueryable<T>, bool, IOrderedQueryable<T>> thenBy,
    bool declaredDescending,
    Func<IOrderedQueryable<T>, IOrderedQueryable<T>>[] tiebreakers) {
    public bool DeclaredDescending { get; } = declaredDescending;

    public IOrderedQueryable<T> OrderBy(IQueryable<T> source, bool descending) {
        return orderBy(source, descending);
    }

    public IOrderedQueryable<T> ThenBy(IOrderedQueryable<T> source, bool descending) {
        return thenBy(source, descending);
    }

    // The key alone: its primary column in the requested (or declared) direction, then its tiebreakers.
    public IOrderedQueryable<T> Apply(IQueryable<T> source, bool? descending) {
        return ApplyTiebreakers(orderBy(source, descending ?? DeclaredDescending));
    }

    public IOrderedQueryable<T> ApplyTiebreakers(IOrderedQueryable<T> ordered) {
        foreach (var tiebreaker in tiebreakers) ordered = tiebreaker(ordered);

        return ordered;
    }
}
