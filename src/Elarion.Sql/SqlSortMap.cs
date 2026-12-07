using Elarion.Paging;

namespace Elarion.Sql;

/// <summary>
/// The sort of a list on the SQL session (spec 0031): an immutable whitelist that maps each sort key a request may
/// name to a generated column of the record (<c>Order.SortBy.CreatedAt</c>), with fixed tiebreakers per key. The paging
/// calls on the session (<see cref="SqlPagingExtensions"/>) read a request's sort through it, so a client can only sort
/// by the columns the handler allows, and no text of the request reaches the statement.
/// </summary>
/// <remarks>
/// The keys, the grammar of a requested sort, the level cap and <see cref="SortKeySet.Validate"/> are those of
/// <see cref="SortKeySet"/>, which <see cref="SortMap{T}"/> on the EF Core tier shares: a sort reads, refuses and is
/// exported to the JSON-RPC schema the same on both tiers. Build the map once and keep it in a <c>static readonly</c>
/// field of the handler, where the schema finds its keys.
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

    private SqlSortMap(Entry[] entries, IReadOnlyList<SortKey> keys, int maxLevels)
        : base(keys, maxLevels) {
        _entries = entries;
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
    /// The columns a request's sort orders by, left to right, each with its direction: the requested keys, then the
    /// declared tiebreakers of the last one. A blank or refused sort is the default key. A column named twice keeps
    /// its first place.
    /// </summary>
    internal SqlOrder Resolve(string? sort) {
        var order = new List<SqlOrderTerm<T>>(4);
        if (ParseLevels(sort, out var levels) is not null || levels is null) {
            AddKey(order, _entries[DefaultIndex], null, true);
        }
        else {
            for (var i = 0; i < levels.Length; i++)
                AddKey(order, _entries[levels[i].Index], levels[i].Descending, i == levels.Length - 1);
        }

        return new SqlOrder([.. order]);

        static void AddKey(List<SqlOrderTerm<T>> order, Entry entry, bool? descending, bool withTiebreakers) {
            Add(order, entry.Column, descending ?? entry.DeclaredDescending);
            if (!withTiebreakers) return;

            foreach (var tiebreaker in entry.Tiebreakers) Add(order, tiebreaker.Column, tiebreaker.Descending);
        }

        static void Add(List<SqlOrderTerm<T>> order, SqlSortColumn<T> column, bool descending) {
            foreach (var term in order)
                if (string.Equals(term.Column.ColumnName, column.ColumnName, StringComparison.Ordinal))
                    return;

            order.Add(new SqlOrderTerm<T>(column, descending));
        }
    }

    internal static SqlSortMap<T> Create(Entry[] entries, IReadOnlyList<SortKey> keys, int maxLevels) {
        return new SqlSortMap<T>(entries, keys, maxLevels);
    }

    internal sealed record Entry(SqlSortColumn<T> Column, bool DeclaredDescending, SqlOrderTerm<T>[] Tiebreakers);

    /// <summary>The resolved order of one request: its terms, never empty.</summary>
    internal readonly record struct SqlOrder(SqlOrderTerm<T>[] Terms);
}

/// <summary>One column of a resolved order and its direction.</summary>
internal readonly record struct SqlOrderTerm<T>(SqlSortColumn<T> Column, bool Descending);

/// <summary>
/// Mutable builder of a <see cref="SqlSortMap{T}"/>, created by <see cref="SqlSortMap{T}.CreateBuilder"/>. Each
/// <see cref="Add"/> opens a key; each <see cref="ThenBy"/> appends a tiebreaker of fixed direction to the key opened
/// last. Use it on one thread, once, and keep the map it builds.
/// </summary>
/// <typeparam name="T">The SQL record the list reads.</typeparam>
public sealed class SqlSortMapBuilder<T> {
    private readonly string _defaultKey;

    // Declaration order; re-adding a key replaces its declaration in place, as SortMapBuilder does.
    private readonly List<(SortKey Key, SqlSortMap<T>.Entry Entry)> _declared = [];
    private readonly List<SqlOrderTerm<T>> _tiebreakers = [];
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
    /// Appends a tiebreaker to the key opened last: a column of fixed direction that orders rows the key leaves equal.
    /// A key whose tiebreakers end with a unique column (the record's key) orders every row, which a keyset page needs.
    /// </summary>
    /// <param name="column">The record's column that breaks ties.</param>
    /// <param name="direction">The tiebreaker's direction; a request's <c>+</c> or <c>-</c> does not change it.</param>
    public SqlSortMapBuilder<T> ThenBy(SqlSortColumn<T> column, SortDirection direction = SortDirection.Ascending) {
        ArgumentNullException.ThrowIfNull(column);
        if (_currentKey is null) throw new InvalidOperationException("ThenBy must follow CreateBuilder or Add.");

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
    public SqlSortMap<T> Build() {
        Flush();
        var keys = new SortKey[_declared.Count];
        var entries = new SqlSortMap<T>.Entry[_declared.Count];
        for (var i = 0; i < _declared.Count; i++) (keys[i], entries[i]) = _declared[i];

        return SqlSortMap<T>.Create(entries, keys, _maxLevels);
    }

    private void Flush() {
        if (_currentKey is null) return;

        var key = new SortKey(
            _currentKey,
            _currentDescending ? SortDirection.Descending : SortDirection.Ascending,
            string.Equals(_currentKey, _defaultKey, StringComparison.OrdinalIgnoreCase));
        var entry = new SqlSortMap<T>.Entry(_currentColumn!, _currentDescending, [.. _tiebreakers]);
        var existing = _declared.FindIndex(declared =>
            string.Equals(declared.Key.Key, _currentKey, StringComparison.OrdinalIgnoreCase));
        if (existing >= 0) _declared[existing] = (key, entry);
        else _declared.Add((key, entry));

        _currentKey = null;
        _currentColumn = null;
        _tiebreakers.Clear();
    }
}
