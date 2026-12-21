using Elarion.Paging;

namespace Elarion.Sql;

/// <summary>
/// The sort of a list on the SQL session (spec 0031): an immutable whitelist that maps each sort key a request may
/// name to a generated column of the record (<c>Order.SortBy.CreatedAt</c>), with fixed tiebreakers per key. The paging
/// calls on the session (<see cref="SqlPagingExtensions"/>) read a request's sort through it, so a client can only sort
/// by the columns the handler allows, and no text of the request reaches the statement.
/// </summary>
/// <remarks>
/// <para>
/// The keys, the grammar of a requested sort, the level cap and <see cref="SortKeySet.Validate"/> are those of
/// <see cref="SortKeySet"/>, which <see cref="SortMap{T}"/> on the EF Core tier shares: a sort reads, refuses and is
/// exported to the JSON-RPC schema the same on both tiers. Build the map once and keep it in a <c>static readonly</c>
/// field of the handler, where the schema finds its keys.
/// </para>
/// <para>
/// A map may declare key families (<see cref="SqlSortMapBuilder{T}.AddFamily"/>) whose keys are known only at run time;
/// a request binds what their names sort by with <see cref="WithFamily"/>, a sortable column of the record that the
/// handler's statement computes.
/// </para>
/// </remarks>
/// <typeparam name="T">The SQL record the list reads.</typeparam>
/// <example>
/// <code>
/// private static readonly SqlSortMap&lt;Order&gt; Sort = SqlSortMap&lt;Order&gt;
///     .CreateBuilder("createdAt", Order.SortBy.CreatedAt, SortDirection.Descending)   // the default sort
///     .ThenBy(Order.SortBy.Id, SortDirection.Descending)                             // stable tiebreaker
///     .Add("customer", Order.SortBy.Customer)
///     .ThenBy(Order.SortBy.Id)
///     .Build();
/// </code>
/// </example>
public sealed class SqlSortMap<T> : SortKeySet {
    // Aligned with Keys: the primary column of the key at the same position, its declared direction and its tiebreakers.
    private readonly Entry[] _entries;

    // Aligned with KeyFamilies: each family's declared direction and tiebreakers, and the resolver bound to it for one
    // request (all null on a built map, which refuses every key of a family).
    private readonly FamilyEntry[] _families;
    private readonly Func<string, SqlSortColumn<T>?>?[] _resolvers;

    private SqlSortMap(
        Entry[] entries, IReadOnlyList<SortKey> keys, FamilyEntry[] families, IReadOnlyList<SortKeyFamily> keyFamilies,
        int maxLevels)
        : base(keys, keyFamilies, maxLevels) {
        _entries = entries;
        _families = families;
        _resolvers = families.Length == 0 ? [] : new Func<string, SqlSortColumn<T>?>?[families.Length];
    }

    // A bound copy: shares the keys, the families and every entry; only the resolvers differ.
    private SqlSortMap(SqlSortMap<T> source, Func<string, SqlSortColumn<T>?>?[] resolvers)
        : base(source) {
        _entries = source._entries;
        _families = source._families;
        _resolvers = resolvers;
    }

    /// <summary>
    /// Starts building a sort map whose first key is the default sort, applied when a request names no key or one the
    /// map does not allow.
    /// </summary>
    /// <param name="key">The default sort key, as clients name it.</param>
    /// <param name="column">The record's column the key sorts by.</param>
    /// <param name="direction">The direction a bare key applies.</param>
    public static SqlSortMapBuilder<T> CreateBuilder(
        string key, SqlSortColumn<T> column, SortDirection direction = SortDirection.Ascending) {
        return new SqlSortMapBuilder<T>(key).Add(key, column, direction);
    }

    /// <summary>
    /// Returns a map with the same keys, families, level cap and default key, and <paramref name="resolve"/> bound to
    /// the family <paramref name="prefix"/>: a requested key of that family orders by the column the resolver answers
    /// for its name, and is an unknown key when it answers <see langword="null"/>. This map is not changed, so the static
    /// map the schema reads stays as declared; bind per request and hand the bound map to
    /// <see cref="SortKeySet.Validate"/> and the paging calls.
    /// </summary>
    /// <remarks>
    /// The column is a sortable column of the record (<c>Row.SortBy.FieldSort</c>) that the handler's statement computes,
    /// for example <c>coalesce((field_values -&gt;&gt; {key})::numeric, 0) AS field_sort</c>; it is never nullable
    /// (ADR-0168), so the statement decides where rows without a value go. A keyset cursor carries the family key it was
    /// read under: a cursor of <c>field:built</c> is refused for <c>field:other</c> even when both order by one column.
    /// Binding copies no key; the new map shares this one's entries.
    /// </remarks>
    /// <param name="prefix">A family's prefix as declared, matched case-insensitively.</param>
    /// <param name="resolve">Answers the column a name of the family orders by, or <see langword="null"/> for an unknown name.</param>
    /// <exception cref="ArgumentException">The map declares no family <paramref name="prefix"/>.</exception>
    public SqlSortMap<T> WithFamily(string prefix, Func<string, SqlSortColumn<T>?> resolve) {
        ArgumentNullException.ThrowIfNull(prefix);
        ArgumentNullException.ThrowIfNull(resolve);

        var resolvers = (Func<string, SqlSortColumn<T>?>?[])_resolvers.Clone();
        resolvers[FamilyIndex(prefix)] = resolve;
        return new SqlSortMap<T>(this, resolvers);
    }

    /// <inheritdoc />
    protected override object? ResolveFamilyKey(int family, string name) {
        return _resolvers[family]?.Invoke(name);
    }

    /// <summary>
    /// The columns a request's sort orders by, left to right, each with its direction: the requested keys, then the
    /// declared tiebreakers of the last one. A blank or refused sort is the default key. A column named twice keeps
    /// its first place. The family keys of the sort, normalized, are part of the order's identity, which a keyset
    /// cursor carries.
    /// </summary>
    internal SqlOrder Resolve(string? sort) {
        var order = new List<SqlOrderTerm<T>>(4);
        string?[]? familyKeys = null;
        if (ParseLevels(sort, out var levels) is not null || levels is null) {
            var fallback = _entries[DefaultIndex];
            AddKey(order, fallback.Column, null, fallback.DeclaredDescending, fallback.Tiebreakers, true);
        }
        else {
            for (var i = 0; i < levels.Length; i++) {
                var level = levels[i];
                var last = i == levels.Length - 1;
                if (level.Index >= 0) {
                    var entry = _entries[level.Index];
                    AddKey(order, entry.Column, level.Descending, entry.DeclaredDescending, entry.Tiebreakers, last);
                    continue;
                }

                var family = _families[level.Family];
                AddKey(order, (SqlSortColumn<T>)level.Bound!, level.Descending, family.DeclaredDescending,
                    family.Tiebreakers, last);
                // The prefix as declared and the name in one case: the key as the cursor knows it, whatever the column.
                (familyKeys ??= new string?[levels.Length])[i] =
                    KeyFamilies[level.Family].Prefix + level.Name!.ToLowerInvariant();
            }
        }

        return new SqlOrder([.. order], familyKeys);

        static void AddKey(
            List<SqlOrderTerm<T>> order, SqlSortColumn<T> column, bool? descending, bool declaredDescending,
            SqlOrderTerm<T>[] tiebreakers, bool withTiebreakers) {
            Add(order, column, descending ?? declaredDescending);
            if (!withTiebreakers) return;

            foreach (var tiebreaker in tiebreakers) Add(order, tiebreaker.Column, tiebreaker.Descending);
        }

        static void Add(List<SqlOrderTerm<T>> order, SqlSortColumn<T> column, bool descending) {
            foreach (var term in order)
                if (string.Equals(term.Column.ColumnName, column.ColumnName, StringComparison.Ordinal))
                    return;

            order.Add(new SqlOrderTerm<T>(column, descending));
        }
    }

    internal static SqlSortMap<T> Create(
        Entry[] entries, IReadOnlyList<SortKey> keys, FamilyEntry[] families, IReadOnlyList<SortKeyFamily> keyFamilies,
        int maxLevels) {
        return new SqlSortMap<T>(entries, keys, families, keyFamilies, maxLevels);
    }

    private int FamilyIndex(string prefix) {
        for (var i = 0; i < KeyFamilies.Count; i++)
            if (string.Equals(KeyFamilies[i].Prefix, prefix, StringComparison.OrdinalIgnoreCase))
                return i;

        throw new ArgumentException($"The sort map declares no key family '{prefix}'.", nameof(prefix));
    }

    internal sealed record Entry(SqlSortColumn<T> Column, bool DeclaredDescending, SqlOrderTerm<T>[] Tiebreakers);

    internal sealed record FamilyEntry(bool DeclaredDescending, SqlOrderTerm<T>[] Tiebreakers);

    /// <summary>
    /// The resolved order of one request: its terms, never empty, and, when the sort names keys of a family, those keys
    /// normalized at their positions in the sort (<see langword="null"/> at a declared key's), else <see langword="null"/>.
    /// </summary>
    internal readonly record struct SqlOrder(SqlOrderTerm<T>[] Terms, string?[]? FamilyKeys = null);
}

/// <summary>One column of a resolved order and its direction.</summary>
internal readonly record struct SqlOrderTerm<T>(SqlSortColumn<T> Column, bool Descending);

/// <summary>
/// Mutable builder of a <see cref="SqlSortMap{T}"/>, created by <see cref="SqlSortMap{T}.CreateBuilder"/>. Each
/// <see cref="Add"/> opens a key and each <see cref="AddFamily"/> a family of keys known only at run time; each
/// <see cref="ThenBy"/> appends a tiebreaker of fixed direction to the key or family opened last. Use it on one thread,
/// once, and keep the map it builds.
/// </summary>
/// <typeparam name="T">The SQL record the list reads.</typeparam>
public sealed class SqlSortMapBuilder<T> {
    private readonly string _defaultKey;

    // Declaration order; re-adding a key (or a family's prefix) replaces its declaration in place, as SortMapBuilder does.
    private readonly List<(SortKey Key, SqlSortMap<T>.Entry Entry)> _declared = [];
    private readonly List<(SortKeyFamily Family, SqlSortMap<T>.FamilyEntry Entry)> _families = [];
    private readonly List<SqlOrderTerm<T>> _tiebreakers = [];

    // The key or family being built: a family when _currentColumn is null.
    private string? _currentKey;
    private SqlSortColumn<T>? _currentColumn;
    private bool _currentDescending;
    private int _maxLevels = SortKeySet.DefaultMaxLevels;

    internal SqlSortMapBuilder(string defaultKey) {
        ArgumentException.ThrowIfNullOrWhiteSpace(defaultKey);
        _defaultKey = defaultKey;
    }

    /// <summary>
    /// Opens an allowed key that sorts by <paramref name="column"/>, in <paramref name="direction"/> unless the request
    /// prefixes the key with <c>+</c> or <c>-</c>.
    /// </summary>
    /// <param name="key">The sort key, as clients name it.</param>
    /// <param name="column">The record's column the key sorts by.</param>
    /// <param name="direction">The direction a bare key applies.</param>
    public SqlSortMapBuilder<T> Add(string key, SqlSortColumn<T> column, SortDirection direction = SortDirection.Ascending) {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(column);

        Flush();
        _currentKey = key;
        _currentColumn = column;
        _currentDescending = direction == SortDirection.Descending;
        return this;
    }

    /// <summary>
    /// Opens a sort key family (ADR-0122): the keys <c>{prefix}{name}</c> whose names are known only at run time. The
    /// <see cref="ThenBy"/> calls that follow are the tiebreakers of the family's keys. The map refuses every key of the
    /// family until a request binds a resolver with <see cref="SqlSortMap{T}.WithFamily"/>, so a forgotten binding fails
    /// closed. Re-adding a prefix replaces its declaration in place.
    /// </summary>
    /// <param name="prefix">
    /// The prefix of the family's keys as clients send it (<c>field:</c>), matched case-insensitively. No declared key
    /// may start with it, and no other family's prefix may start with it or it with theirs; <see cref="Build"/> checks.
    /// </param>
    /// <param name="direction">The direction a bare key of the family applies; a request's <c>+</c> or <c>-</c> overrides it.</param>
    /// <exception cref="ArgumentException">
    /// <paramref name="prefix"/> is blank, contains a comma or white space, or starts with <c>+</c> or <c>-</c>.
    /// </exception>
    public SqlSortMapBuilder<T> AddFamily(string prefix, SortDirection direction = SortDirection.Ascending) {
        CheckPrefix(prefix);

        Flush();
        _currentKey = prefix;
        _currentColumn = null;
        _currentDescending = direction == SortDirection.Descending;
        return this;
    }

    /// <summary>
    /// Appends a tiebreaker to the key or family opened last: a column of fixed direction that orders rows the key leaves
    /// equal. A key whose tiebreakers end with a unique column (the record's key) orders every row, which a keyset page
    /// needs.
    /// </summary>
    /// <param name="column">The record's column that breaks ties.</param>
    /// <param name="direction">The tiebreaker's direction; a request's <c>+</c> or <c>-</c> does not change it.</param>
    public SqlSortMapBuilder<T> ThenBy(SqlSortColumn<T> column, SortDirection direction = SortDirection.Ascending) {
        ArgumentNullException.ThrowIfNull(column);
        if (_currentKey is null) throw new InvalidOperationException("ThenBy must follow CreateBuilder, Add or AddFamily.");

        _tiebreakers.Add(new SqlOrderTerm<T>(column, direction == SortDirection.Descending));
        return this;
    }

    /// <summary>
    /// Sets the most keys one sort may combine (<c>+city,-name</c> is two); a longer sort is refused like an unknown
    /// key. <see cref="SortKeySet.DefaultMaxLevels"/> unless set; <c>1</c> allows a single key only.
    /// </summary>
    /// <param name="levels">The most keys per sort, at least 1.</param>
    public SqlSortMapBuilder<T> MaxLevels(int levels) {
        ArgumentOutOfRangeException.ThrowIfLessThan(levels, 1);
        _maxLevels = levels;
        return this;
    }

    /// <summary>Builds the immutable map. Later calls on this builder do not change it.</summary>
    /// <exception cref="ArgumentException">
    /// A declared key starts with a family's prefix, or one family's prefix starts with another's, compared
    /// case-insensitively: a requested key would read two ways.
    /// </exception>
    public SqlSortMap<T> Build() {
        Flush();
        var keys = new SortKey[_declared.Count];
        var entries = new SqlSortMap<T>.Entry[_declared.Count];
        for (var i = 0; i < _declared.Count; i++) (keys[i], entries[i]) = _declared[i];

        var families = new SortKeyFamily[_families.Count];
        var familyEntries = new SqlSortMap<T>.FamilyEntry[_families.Count];
        for (var i = 0; i < _families.Count; i++) (families[i], familyEntries[i]) = _families[i];

        return SqlSortMap<T>.Create(entries, keys, familyEntries, families, _maxLevels);
    }

    // FR-003's rules for one prefix, as SortMapBuilder checks them (SortKeyFamily keeps them internal to Elarion.Paging).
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

        var direction = _currentDescending ? SortDirection.Descending : SortDirection.Ascending;
        if (_currentColumn is null) {
            var family = (new SortKeyFamily(_currentKey, direction),
                new SqlSortMap<T>.FamilyEntry(_currentDescending, [.. _tiebreakers]));
            var declaredFamily = _families.FindIndex(declared =>
                string.Equals(declared.Family.Prefix, _currentKey, StringComparison.OrdinalIgnoreCase));
            if (declaredFamily >= 0) _families[declaredFamily] = family;
            else _families.Add(family);
        }
        else {
            var key = new SortKey(
                _currentKey, direction, string.Equals(_currentKey, _defaultKey, StringComparison.OrdinalIgnoreCase));
            var entry = new SqlSortMap<T>.Entry(_currentColumn, _currentDescending, [.. _tiebreakers]);
            var existing = _declared.FindIndex(declared =>
                string.Equals(declared.Key.Key, _currentKey, StringComparison.OrdinalIgnoreCase));
            if (existing >= 0) _declared[existing] = (key, entry);
            else _declared.Add((key, entry));
        }

        _currentKey = null;
        _currentColumn = null;
        _tiebreakers.Clear();
    }
}
