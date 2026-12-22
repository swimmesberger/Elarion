using System.Linq.Expressions;
using System.Runtime.CompilerServices;

namespace Elarion.EntityFrameworkCore.BulkOperations;

/// <summary>
/// Says what <c>ExecuteUpsertAsync</c> does with an incoming row whose match key is already stored: which key
/// matches, and whether the stored row is updated, in which columns, to what and when, or left.
/// </summary>
/// <remarks>
/// <para>
/// The builder only records; the call checks what it recorded against the model before it touches the
/// database, and fails with a message that names the member when the configuration cannot run. Without
/// <see cref="Match{TKey}"/> the primary key matches.
/// </para>
/// <para>
/// What a matching stored row takes: with nothing named, every written column of the incoming row except the
/// match key's and the primary key's, so the stored row keeps its identity; with
/// <see cref="SetProperties{TProperties}"/> the named columns; with <see cref="SetAllExcept{TProperties}"/> every
/// written column but the named ones, the match key's and the primary key's. Each
/// <see cref="SetProperty{TProperty}(Expression{Func{TEntity, TProperty}}, TProperty)"/> adds its column, or replaces
/// the value a list gave it; with only <c>SetProperty</c> calls, exactly those columns change.
/// <see cref="Where"/> gates the update; <see cref="DoNothing"/> leaves the stored row as it is.
/// </para>
/// <para>
/// A value or a condition is a lambda over the stored row and the incoming row, <c>(stored, incoming) =&gt; …</c>,
/// translated to SQL by a small grammar: the mapped scalar properties of both rows (members of complex properties
/// included), constants and captured variables (sent as parameters, never as text), <c>+ - * /</c> and unary minus
/// on numbers, <c>== != &lt; &lt;= &gt; &gt;=</c>, <c>&amp;&amp; || !</c>, <c>??</c>, <c>?:</c>, a comparison
/// with <see langword="null"/>, and <c>HasValue</c> and <c>Value</c> of a nullable value. Nulls behave as in C#:
/// two nulls are equal, and an ordered comparison with a null is false. Anything else (a method call, a
/// navigation, arithmetic or an ordered comparison on a property with a value converter, a string concatenation,
/// a property of a captured object) fails the call before the database is touched, with a message that names the
/// expression.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// // Insert the new tags, leave the stored ones, matched by the unique name
/// await db.Tags.ExecuteUpsertAsync(tags, u => u.Match(t => t.Name).DoNothing(), ct);
///
/// // Match on a unique index over two properties; the stored rows keep their primary key
/// await db.Readings.ExecuteUpsertAsync(readings, u => u.Match(r => new { r.DeviceId, r.At }), ct);
///
/// // Change only these two columns of a stored reading
/// await db.Readings.ExecuteUpsertAsync(readings, u => u
///     .Match(r => new { r.DeviceId, r.At })
///     .SetProperties(r => new { r.Value, r.ReceivedAt }), ct);
///
/// // Every incoming value but the creation time, and mark the row as imported
/// await db.Customers.ExecuteUpsertAsync(customers, u => u
///     .SetAllExcept(c => c.CreatedAt)
///     .SetProperty(c => c.Source, "import"), ct);
///
/// // Add the incoming hits to the stored ones
/// await db.Counters.ExecuteUpsertAsync(counters, u => u
///     .SetProperty(c => c.Hits, (stored, incoming) => stored.Hits + incoming.Hits), ct);
///
/// // Take the incoming reading only when it is newer than the stored one
/// await db.Readings.ExecuteUpsertAsync(readings, u => u
///     .Match(r => new { r.DeviceId, r.At })
///     .Where((stored, incoming) => incoming.ReceivedAt > stored.ReceivedAt), ct);
/// </code>
/// </example>
/// <typeparam name="TEntity">The entity type of the set.</typeparam>
public sealed class UpsertBuilder<TEntity> where TEntity : class {
    private readonly List<LambdaExpression> _matches = [];
    private readonly List<LambdaExpression> _setProperties = [];
    private readonly List<LambdaExpression> _setAllExcept = [];
    private readonly List<BulkSetter> _setters = [];
    private readonly List<LambdaExpression> _conditions = [];
    private bool _doNothing;

    internal UpsertBuilder() {
    }

    /// <summary>
    /// Names the key that decides whether an incoming row is already stored: one property (<c>e =&gt; e.Sku</c>)
    /// or several as an anonymous type (<c>e =&gt; new { e.Sku, e.Currency }</c>), as <c>HasKey</c> and
    /// <c>HasIndex</c> take them. The properties must be those of a key or of a unique index of the model; a
    /// unique index with a filter matches the rows the index covers.
    /// </summary>
    /// <param name="key">The match key's properties.</param>
    /// <returns>This builder.</returns>
    public UpsertBuilder<TEntity> Match<TKey>(Expression<Func<TEntity, TKey>> key) {
        ArgumentNullException.ThrowIfNull(key);
        _matches.Add(key);
        return this;
    }

    /// <summary>
    /// Sets <paramref name="property"/> of a matching stored row to <paramref name="value"/>, which reaches the
    /// database as a parameter, through the property's value converter.
    /// </summary>
    /// <remarks>
    /// Adds the column to the update, or replaces the incoming value a list
    /// (<see cref="SetProperties{TProperties}"/>, <see cref="SetAllExcept{TProperties}"/>) gave it. A property may be
    /// set once; it must be written by the insert, and be no column of the match key or the primary key.
    /// </remarks>
    /// <param name="property">The property, <c>e =&gt; e.A</c>, a member of a complex property included.</param>
    /// <param name="value">The value every updated row takes.</param>
    /// <returns>This builder.</returns>
    // Preferred to the lambda overload when both apply, which is the case for a null or default constant only: a
    // lambda never converts to TProperty, while null converts to an Expression too.
    [OverloadResolutionPriority(1)]
    public UpsertBuilder<TEntity> SetProperty<TProperty>(
        Expression<Func<TEntity, TProperty>> property,
        TProperty value) {
        ArgumentNullException.ThrowIfNull(property);
        _setters.Add(new BulkSetter { Property = property, Constant = value });
        return this;
    }

    /// <summary>
    /// Sets <paramref name="property"/> of a matching stored row to the value <paramref name="value"/> computes
    /// from the stored row and the incoming row, <c>(stored, incoming) =&gt; stored.Hits + incoming.Hits</c>.
    /// </summary>
    /// <remarks>
    /// Adds the column to the update, or replaces the incoming value a list gave it, under the rules of the
    /// constant overload. <c>stored</c> is the row as it was before the update, in every assignment. The lambda
    /// is translated by the grammar the type's remarks describe; a captured variable is read once, when the call
    /// is made, and sent as a parameter.
    /// </remarks>
    /// <param name="property">The property, <c>e =&gt; e.A</c>, a member of a complex property included.</param>
    /// <param name="value">The value, over the stored row and the incoming row.</param>
    /// <returns>This builder.</returns>
    public UpsertBuilder<TEntity> SetProperty<TProperty>(
        Expression<Func<TEntity, TProperty>> property,
        Expression<Func<TEntity, TEntity, TProperty>> value) {
        ArgumentNullException.ThrowIfNull(property);
        ArgumentNullException.ThrowIfNull(value);
        _setters.Add(new BulkSetter { Property = property, Value = value });
        return this;
    }

    /// <summary>
    /// Names the columns a matching stored row takes from the incoming row, and no others: one property
    /// (<c>e =&gt; e.A</c>) or several as an anonymous type (<c>e =&gt; new { e.A, e.B }</c>).
    /// </summary>
    /// <remarks>
    /// A complex property stands for all of its columns. Cannot be combined with
    /// <see cref="SetAllExcept{TProperties}"/>.
    /// </remarks>
    /// <param name="properties">The properties to update.</param>
    /// <returns>This builder.</returns>
    public UpsertBuilder<TEntity> SetProperties<TProperties>(Expression<Func<TEntity, TProperties>> properties) {
        ArgumentNullException.ThrowIfNull(properties);
        _setProperties.Add(properties);
        return this;
    }

    /// <summary>
    /// Lets a matching stored row take every written column of the incoming row except the named ones (and, as
    /// always, the match key's and the primary key's): one property (<c>e =&gt; e.A</c>) or several as an
    /// anonymous type (<c>e =&gt; new { e.A, e.B }</c>).
    /// </summary>
    /// <remarks>
    /// A complex property stands for all of its columns. Cannot be combined with
    /// <see cref="SetProperties{TProperties}"/>.
    /// </remarks>
    /// <param name="properties">The properties to keep as stored.</param>
    /// <returns>This builder.</returns>
    public UpsertBuilder<TEntity> SetAllExcept<TProperties>(Expression<Func<TEntity, TProperties>> properties) {
        ArgumentNullException.ThrowIfNull(properties);
        _setAllExcept.Add(properties);
        return this;
    }

    /// <summary>
    /// Updates a matching stored row only when <paramref name="condition"/> holds for it and the incoming row,
    /// <c>(stored, incoming) =&gt; incoming.ReceivedAt &gt; stored.ReceivedAt</c>.
    /// </summary>
    /// <remarks>
    /// The condition gates the update only: a matching stored row that fails it is left as it is, its incoming
    /// row is not inserted, and the call does not count it. Without a column named, the update is the default
    /// one. Called once; cannot be combined with <see cref="DoNothing"/>.
    /// </remarks>
    /// <param name="condition">The condition, over the stored row and the incoming row.</param>
    /// <returns>This builder.</returns>
    public UpsertBuilder<TEntity> Where(Expression<Func<TEntity, TEntity, bool>> condition) {
        ArgumentNullException.ThrowIfNull(condition);
        _conditions.Add(condition);
        return this;
    }

    /// <summary>
    /// Leaves a stored row whose match key an incoming row has, and inserts the others. The call then answers
    /// the number of rows inserted. Cannot be combined with a setter, a list or a condition.
    /// </summary>
    /// <returns>This builder.</returns>
    public UpsertBuilder<TEntity> DoNothing() {
        _doNothing = true;
        return this;
    }

    internal BulkWriteSpec Build() {
        return new BulkWriteSpec {
            Verb = BulkWriteVerb.Upsert,
            Matches = [.. _matches],
            SetPropertiesLists = [.. _setProperties],
            SetAllExceptLists = [.. _setAllExcept],
            Setters = [.. _setters],
            Conditions = [.. _conditions],
            DoNothing = _doNothing
        };
    }
}
