using System.Linq.Expressions;

namespace Elarion.Paging;

/// <summary>
/// Mutable, fluent builder for <see cref="SortMap{T}"/>. Create one with
/// <see cref="SortMap{T}.CreateBuilder{TKey}(string, Expression{Func{T, TKey}}, SortDirection)"/>, add
/// the allowed sort keys (each optionally extended with <see cref="ThenBy{TKey}"/> tiebreakers), then
/// call <see cref="Build"/> to produce an immutable map.
/// </summary>
/// <remarks>
/// The builder is not thread-safe; populate it on a single thread (typically once at startup) and
/// share the immutable <see cref="SortMap{T}"/> it produces. Each <see cref="Add{TKey}"/> (and the
/// initial <c>CreateBuilder</c>) opens a new sort entry, and each <see cref="AddFamily"/> a family of keys known only
/// at run time; subsequent <see cref="ThenBy{TKey}"/> calls append fixed-direction tiebreakers to the entry or family
/// currently being built.
/// </remarks>
/// <typeparam name="T">The entity type being sorted.</typeparam>
public sealed class SortMapBuilder<T> {
    private readonly Dictionary<string, SortEntry<T>> _entries = new(StringComparer.OrdinalIgnoreCase);

    // Declaration order of the families; re-adding a prefix replaces its declaration in place, as for a key.
    private readonly List<(SortKeyFamily Family, SortFamilyEntry<T> Entry)> _families = new();

    private readonly string _defaultKey;
    private readonly List<Func<IOrderedQueryable<T>, IOrderedQueryable<T>>> _tiebreakers = new();

    // Declaration order of the keys and their declared primary direction, for SortMap<T>.Keys; re-adding a key
    // replaces its declaration in place.
    private readonly List<SortKey> _keys = new();

    // The entry being built: a key (with its primary column) or, when _currentPrimary is null, a family.
    private string? _currentKey;
    private SortKeySelector<T>? _currentPrimary;
    private bool _currentPrimaryDescending;
    private int _maxLevels = SortKeySet.DefaultMaxLevels;

    internal SortMapBuilder(string defaultKey) {
        ArgumentException.ThrowIfNullOrWhiteSpace(defaultKey);
        _defaultKey = defaultKey;
    }

    /// <summary>
    /// Opens a new allowed sort entry whose primary column is <paramref name="selector"/>, applied in
    /// <paramref name="direction"/> by default, and returns the builder for chaining. A client may flip
    /// the primary direction at request time with a leading <c>-</c>/<c>+</c>; appended
    /// <see cref="ThenBy{TKey}"/> tiebreakers keep their declared direction.
    /// </summary>
    /// <typeparam name="TKey">The type of the sort key.</typeparam>
    /// <param name="key">The sort key, as clients reference it.</param>
    /// <param name="selector">The primary key selector for this sort.</param>
    /// <param name="direction">The default direction for the primary column.</param>
    public SortMapBuilder<T> Add<TKey>(
        string key, Expression<Func<T, TKey>> selector, SortDirection direction = SortDirection.Ascending) {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(selector);

        Flush();
        _currentKey = key;
        _currentPrimaryDescending = direction == SortDirection.Descending;
        _currentPrimary = SortKeySelector<T>.By(selector);
        return this;
    }

    /// <summary>
    /// Opens a sort key family (ADR-0122): the keys <c>{prefix}{name}</c> whose names are known only at run time, such
    /// as <c>field:built</c> for fields an administrator defines. The <see cref="ThenBy{TKey}"/> calls that follow are the
    /// tiebreakers of the family's keys. The map refuses every key of the family until a request binds a resolver with
    /// <see cref="SortMap{T}.WithFamily"/>, so a forgotten binding fails closed. Re-adding a prefix replaces its
    /// declaration in place.
    /// </summary>
    /// <param name="prefix">
    /// The prefix of the family's keys as clients send it (<c>field:</c>), matched case-insensitively. No declared key
    /// may start with it, and no other family's prefix may start with it or it with theirs; <see cref="Build"/> checks.
    /// </param>
    /// <param name="direction">The direction a bare key of the family applies; a request's <c>+</c> or <c>-</c> overrides it.</param>
    /// <exception cref="ArgumentException">
    /// <paramref name="prefix"/> is blank, contains a comma or white space, or starts with <c>+</c> or <c>-</c>.
    /// </exception>
    /// <example>
    /// <code>
    /// private static readonly SortMap&lt;Property&gt; Sort = SortMap&lt;Property&gt;
    ///     .CreateBuilder("name", p =&gt; p.Name).ThenBy(p =&gt; p.Id)
    ///     .AddFamily("field:")      // keys "field:&lt;name&gt;", ascending unless the request says otherwise
    ///     .ThenBy(p =&gt; p.Id)        // the tiebreakers of the family's keys
    ///     .Build();
    /// </code>
    /// </example>
    public SortMapBuilder<T> AddFamily(string prefix, SortDirection direction = SortDirection.Ascending) {
        CheckPrefix(prefix);

        Flush();
        _currentKey = prefix;
        _currentPrimary = null;
        _currentPrimaryDescending = direction == SortDirection.Descending;
        return this;
    }

    /// <summary>
    /// Sets the most keys one sort may combine (<c>+city,-name</c> is two); a longer sort is refused like an unknown
    /// key. <see cref="SortKeySet.DefaultMaxLevels"/> unless set; <c>1</c> allows a single key only.
    /// </summary>
    /// <param name="levels">The most keys per sort, at least 1.</param>
    public SortMapBuilder<T> MaxLevels(int levels) {
        ArgumentOutOfRangeException.ThrowIfLessThan(levels, 1);
        _maxLevels = levels;
        return this;
    }

    /// <summary>
    /// Appends a fixed-direction tiebreaker column to the sort entry (or key family) currently being built, producing a
    /// stable composite order (for example a unique key after a non-unique sort column). Tiebreakers are
    /// not affected by a client's <c>-</c>/<c>+</c> prefix.
    /// </summary>
    /// <typeparam name="TKey">The type of the tiebreaker key.</typeparam>
    /// <param name="selector">The tiebreaker key selector.</param>
    /// <param name="direction">The direction for this tiebreaker column.</param>
    public SortMapBuilder<T> ThenBy<TKey>(
        Expression<Func<T, TKey>> selector, SortDirection direction = SortDirection.Ascending) {
        ArgumentNullException.ThrowIfNull(selector);
        if (_currentKey is null) throw new InvalidOperationException("ThenBy must follow CreateBuilder, Add or AddFamily.");

        var descending = direction == SortDirection.Descending;
        _tiebreakers.Add(ordered =>
            descending ? ordered.ThenByDescending(selector) : ordered.ThenBy(selector));
        return this;
    }

    /// <summary>
    /// Builds an immutable <see cref="SortMap{T}"/>. Further calls on this builder do not affect maps already built.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// A declared key starts with a family's prefix, or one family's prefix starts with another's, compared
    /// case-insensitively: a requested key would read two ways.
    /// </exception>
    public SortMap<T> Build() {
        Flush();
        var keys = _keys.ToArray();
        var entries = new SortEntry<T>[keys.Length];
        for (var i = 0; i < keys.Length; i++) entries[i] = _entries[keys[i].Key];

        var families = new SortKeyFamily[_families.Count];
        var familyEntries = new SortFamilyEntry<T>[_families.Count];
        for (var i = 0; i < families.Length; i++) (families[i], familyEntries[i]) = _families[i];

        return new SortMap<T>(entries, keys, familyEntries, families, _maxLevels);
    }

    // The rules SortKeySet checks again when the map is built; checked here so the exception names the call at fault.
    private static void CheckPrefix(string prefix) {
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        if (prefix[0] is '+' or '-')
            throw new ArgumentException(
                $"The key family prefix '{prefix}' starts with '{prefix[0]}', which a requested key uses for its direction.",
                nameof(prefix));

        foreach (var c in prefix)
            if (c == ',' || char.IsWhiteSpace(c))
                throw new ArgumentException(
                    $"The key family prefix '{prefix}' contains a comma or white space, which separate requested keys.",
                    nameof(prefix));
    }

    private void Flush() {
        if (_currentKey is null) return;

        var primaryDeclaredDescending = _currentPrimaryDescending;
        var direction = primaryDeclaredDescending ? SortDirection.Descending : SortDirection.Ascending;
        if (_currentPrimary is null) {
            var family = (new SortKeyFamily(_currentKey, direction),
                new SortFamilyEntry<T>(primaryDeclaredDescending, _tiebreakers.ToArray()));
            var declaredFamily = _families.FindIndex(f =>
                string.Equals(f.Family.Prefix, _currentKey, StringComparison.OrdinalIgnoreCase));
            if (declaredFamily >= 0) _families[declaredFamily] = family;
            else _families.Add(family);

            _currentKey = null;
            _tiebreakers.Clear();
            return;
        }

        _entries[_currentKey] = new SortEntry<T>(_currentPrimary, primaryDeclaredDescending, _tiebreakers.ToArray());

        var declared = new SortKey(_currentKey, direction,
            string.Equals(_currentKey, _defaultKey, StringComparison.OrdinalIgnoreCase));
        var existing = _keys.FindIndex(k => string.Equals(k.Key, _currentKey, StringComparison.OrdinalIgnoreCase));
        if (existing >= 0) _keys[existing] = declared;
        else _keys.Add(declared);

        _currentKey = null;
        _currentPrimary = null;
        _tiebreakers.Clear();
    }
}
