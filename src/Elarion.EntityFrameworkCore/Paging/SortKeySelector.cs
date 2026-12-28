using System.Linq.Expressions;

namespace Elarion.Paging;

/// <summary>
/// What a key of a sort key family orders by: a typed selector and where rows without a value go. A family resolver
/// bound with <see cref="SortMap{T}.WithFamily"/> answers one per name it knows (ADR-0122); create it with
/// <see cref="By{TKey}"/>.
/// </summary>
/// <remarks>
/// The order is built from the typed expression with <c>OrderBy</c>/<c>ThenBy</c>, as a declared key's is: no dynamic
/// LINQ and no reflection over members, so it stays AOT-safe and translates on any LINQ provider that translates the
/// selector.
/// </remarks>
/// <typeparam name="T">The entity type being sorted.</typeparam>
/// <example>
/// <code>
/// var sort = Sort.WithFamily("field:", name =&gt; fields.TryGetValue(name, out var field)
///     ? SortKeySelector&lt;Property&gt;.By(p =&gt; JsonMember.Number(p.FieldValues, field.Key), SortNulls.Last)
///     : null);
/// </code>
/// </example>
public abstract class SortKeySelector<T> {
    private protected SortKeySelector(SortNulls nulls) {
        Nulls = nulls;
    }

    /// <summary>Where rows whose value is <see langword="null"/> go.</summary>
    public SortNulls Nulls { get; }

    /// <summary>
    /// Creates what a key of a family orders by: <paramref name="selector"/> in the direction the request (or the
    /// family's declaration) asks for, with the rows whose value is <see langword="null"/> placed by
    /// <paramref name="nulls"/>. <see cref="SortNulls.Last"/> and <see cref="SortNulls.First"/> order by whether the value
    /// is <see langword="null"/> first, in a fixed direction, so the nulls stay at their end whichever way the key sorts.
    /// </summary>
    /// <typeparam name="TKey">The type of the sort value.</typeparam>
    /// <param name="selector">The value the key orders by, an expression the query's provider translates.</param>
    /// <param name="nulls">Where rows without a value go; <see cref="SortNulls.Default"/> adds nothing to the order.</param>
    /// <exception cref="ArgumentException">
    /// <paramref name="nulls"/> places nulls, but <typeparamref name="TKey"/> is a value type that cannot be
    /// <see langword="null"/>.
    /// </exception>
    public static SortKeySelector<T> By<TKey>(Expression<Func<T, TKey>> selector, SortNulls nulls = SortNulls.Default) {
        ArgumentNullException.ThrowIfNull(selector);
        if (nulls is not (SortNulls.Default or SortNulls.First or SortNulls.Last))
            throw new ArgumentOutOfRangeException(nameof(nulls), nulls, "Not a null placement.");
        // default(TKey) is null for a reference type and a Nullable<>, and a value for any other value type.
        if (nulls != SortNulls.Default && default(TKey) is not null)
            throw new ArgumentException(
                $"A sort value of type {typeof(TKey).Name} is never null, so it has no nulls to place.", nameof(nulls));

        return new Typed<TKey>(selector, nulls);
    }

    /// <summary>Orders <paramref name="source"/> by the key: the first key of a sort.</summary>
    internal abstract IOrderedQueryable<T> OrderBy(IQueryable<T> source, bool descending);

    /// <summary>Orders the rows <paramref name="source"/> leaves equal by the key: a later key of a sort.</summary>
    internal abstract IOrderedQueryable<T> ThenBy(IOrderedQueryable<T> source, bool descending);

    private sealed class Typed<TKey> : SortKeySelector<T> {
        private readonly Expression<Func<T, TKey>> _selector;

        // selector == null over the selector's own parameter; false sorts before true, so ascending puts nulls last.
        private readonly Expression<Func<T, bool>>? _isNull;

        public Typed(Expression<Func<T, TKey>> selector, SortNulls nulls)
            : base(nulls) {
            _selector = selector;
            if (nulls != SortNulls.Default)
                _isNull = Expression.Lambda<Func<T, bool>>(
                    Expression.Equal(selector.Body, Expression.Constant(null, typeof(TKey))), selector.Parameters);
        }

        internal override IOrderedQueryable<T> OrderBy(IQueryable<T> source, bool descending) {
            if (_isNull is null) return descending ? source.OrderByDescending(_selector) : source.OrderBy(_selector);

            var grouped = Nulls == SortNulls.Last ? source.OrderBy(_isNull) : source.OrderByDescending(_isNull);
            return descending ? grouped.ThenByDescending(_selector) : grouped.ThenBy(_selector);
        }

        internal override IOrderedQueryable<T> ThenBy(IOrderedQueryable<T> source, bool descending) {
            if (_isNull is not null)
                source = Nulls == SortNulls.Last ? source.ThenBy(_isNull) : source.ThenByDescending(_isNull);

            return descending ? source.ThenByDescending(_selector) : source.ThenBy(_selector);
        }
    }
}
