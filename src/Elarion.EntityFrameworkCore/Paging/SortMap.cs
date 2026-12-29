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
/// <see cref="SortKeySet"/>, which the SQL tier's sort map shares. Keys known only at run time belong to a key family
/// (<see cref="SortMapBuilder{T}.AddFamily"/>), which a request binds with <see cref="WithFamily"/>; the static map
/// stays as declared.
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

    // Aligned with KeyFamilies: each family's declared direction and tiebreakers, and the resolver bound to it for one
    // request (all null on a built map, which refuses every key of a family).
    private readonly SortFamilyEntry<T>[] _families;
    private readonly Func<string, SortKeySelector<T>?>?[] _resolvers;

    internal SortMap(
        SortEntry<T>[] entries, IReadOnlyList<SortKey> keys,
        SortFamilyEntry<T>[] families, IReadOnlyList<SortKeyFamily> keyFamilies, int maxLevels)
        : base(keys, keyFamilies, maxLevels) {
        _entries = entries;
        _families = families;
        _resolvers = families.Length == 0 ? [] : new Func<string, SortKeySelector<T>?>?[families.Length];
    }

    // A bound copy: shares the keys, the families and every entry; only the resolvers differ.
    private SortMap(SortMap<T> source, Func<string, SortKeySelector<T>?>?[] resolvers)
        : base(source) {
        _entries = source._entries;
        _families = source._families;
        _resolvers = resolvers;
    }

    /// <summary>
    /// Starts building a sort map whose first entry is the default sort, applied when the request
    /// specifies no key or a key that is not whitelisted. Chain <see cref="SortMapBuilder{T}.ThenBy{TKey}"/>
    /// to add tiebreakers, <see cref="SortMapBuilder{T}.Add{TKey}"/> for each additional allowed key and
    /// <see cref="SortMapBuilder{T}.AddFamily"/> for each family of keys known only at run time, then call
    /// <see cref="SortMapBuilder{T}.Build"/>.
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
    /// Returns a map with the same keys, families, level cap and default key, and <paramref name="resolve"/> bound to
    /// the family <paramref name="prefix"/>: a requested key of that family is ordered by what the resolver answers for
    /// its name, and is an unknown key when it answers <see langword="null"/>. This map is not changed, so the static
    /// map the schema reads stays as declared; bind per request, from the definitions the handler loaded anyway, and
    /// hand the bound map to <see cref="SortKeySet.Validate"/>, <see cref="Apply"/> and the paging calls.
    /// </summary>
    /// <remarks>
    /// Binding copies no key and compiles nothing: the new map shares this one's entries. A map may declare several
    /// families; chain one call per family. The resolver is asked once per family key each time a sort is read, with the
    /// name as the request wrote it: look it up, never build an expression from its text.
    /// </remarks>
    /// <param name="prefix">A family's prefix as declared, matched case-insensitively.</param>
    /// <param name="resolve">Answers what a name of the family orders by, or <see langword="null"/> for an unknown name.</param>
    /// <exception cref="ArgumentException">The map declares no family <paramref name="prefix"/>.</exception>
    /// <example>
    /// <code>
    /// var sort = Sort.WithFamily("field:", name =&gt; fields.TryGetValue(name, out var field)
    ///     ? SortKeySelector&lt;Property&gt;.By(p =&gt; JsonMember.Number(p.FieldValues, field.Key), SortNulls.Last)
    ///     : null);
    /// if (sort.Validate(request.Sort) is { } badSort) return badSort;
    /// var page = await query.ToOffsetPageAsync(request, selector, sort, maxSize: 100, ct);
    /// </code>
    /// </example>
    public SortMap<T> WithFamily(string prefix, Func<string, SortKeySelector<T>?> resolve) {
        ArgumentNullException.ThrowIfNull(prefix);
        ArgumentNullException.ThrowIfNull(resolve);

        var resolvers = (Func<string, SortKeySelector<T>?>?[])_resolvers.Clone();
        resolvers[FamilyIndex(prefix)] = resolve;
        return new SortMap<T>(this, resolvers);
    }

    /// <summary>
    /// Applies the sort named by <paramref name="sort"/>, falling back to the default key when the sort is
    /// blank or not allowed. The sort is one key or a comma-separated list of keys (<c>+city,-name</c>), each
    /// <c>key</c>, <c>+key</c> (ascending) or <c>-key</c> (descending); a <b>bare</b> key applies the key's declared
    /// direction — which is descending for a key declared <see cref="SortDirection.Descending"/>, so a client
    /// asking for ascending must send <c>+key</c>. The keys order from left to right (<c>OrderBy</c>, then
    /// <c>ThenBy</c>), and the declared tiebreakers of the <b>last</b> key follow in their fixed direction, so the
    /// order stays stable. A single key keeps its own tiebreakers, as before. A key of a family orders by what the
    /// family's bound resolver answered, in the family's declared direction when bare, with the family's tiebreakers.
    /// </summary>
    /// <remarks>
    /// The silent fallback suits a list that must always render. Check the sort with
    /// <see cref="SortKeySet.Validate"/> first when an unknown key is a client bug that should be reported rather
    /// than masked. A sort is not allowed when a key is unknown or repeated, or when it combines more than
    /// <see cref="SortKeySet.MaxLevels"/> keys.
    /// </remarks>
    public IOrderedQueryable<T> Apply(IQueryable<T> source, string? sort) {
        ArgumentNullException.ThrowIfNull(source);

        if (ParseLevels(sort, out var levels) is not null || levels is null) {
            var fallback = _entries[DefaultIndex];
            return fallback.ApplyTiebreakers(fallback.Primary.OrderBy(source, fallback.DeclaredDescending));
        }

        IOrderedQueryable<T>? ordered = null;
        SortFamilyEntry<T> last = null!;
        foreach (var level in levels) {
            SortKeySelector<T> primary;
            if (level.Index >= 0) {
                var entry = _entries[level.Index];
                (primary, last) = (entry.Primary, entry);
            }
            else {
                primary = (SortKeySelector<T>)level.Bound!;
                last = _families[level.Family];
            }

            var descending = level.Descending ?? last.DeclaredDescending;
            ordered = ordered is null ? primary.OrderBy(source, descending) : primary.ThenBy(ordered, descending);
        }

        return last.ApplyTiebreakers(ordered!);
    }

    /// <inheritdoc />
    protected override object? ResolveFamilyKey(int family, string name) {
        return _resolvers[family]?.Invoke(name);
    }

    private int FamilyIndex(string prefix) {
        for (var i = 0; i < KeyFamilies.Count; i++)
            if (string.Equals(KeyFamilies[i].Prefix, prefix, StringComparison.OrdinalIgnoreCase))
                return i;

        throw new ArgumentException($"The sort map declares no key family '{prefix}'.", nameof(prefix));
    }
}

/// <summary>
/// A family of a built <see cref="SortMap{T}"/>: the direction a bare key of it applies and the tiebreakers that follow
/// it as the last key. A declared key is one with its own primary column (<see cref="SortEntry{T}"/>).
/// </summary>
internal class SortFamilyEntry<T>(bool declaredDescending, Func<IOrderedQueryable<T>, IOrderedQueryable<T>>[] tiebreakers) {
    public bool DeclaredDescending { get; } = declaredDescending;

    public IOrderedQueryable<T> ApplyTiebreakers(IOrderedQueryable<T> ordered) {
        foreach (var tiebreaker in tiebreakers) ordered = tiebreaker(ordered);

        return ordered;
    }
}

/// <summary>
/// One key of a built <see cref="SortMap{T}"/>: its primary column, the direction a bare key applies, and its
/// tiebreakers. A key of a family takes its primary column from the family's resolver and the rest from its family, so
/// both go through one path in <see cref="SortMap{T}.Apply"/>.
/// </summary>
internal sealed class SortEntry<T>(
    SortKeySelector<T> primary,
    bool declaredDescending,
    Func<IOrderedQueryable<T>, IOrderedQueryable<T>>[] tiebreakers)
    : SortFamilyEntry<T>(declaredDescending, tiebreakers) {
    public SortKeySelector<T> Primary { get; } = primary;
}
