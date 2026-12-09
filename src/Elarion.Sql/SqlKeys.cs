using System.Buffers;
using System.Collections;
using System.ComponentModel;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Elarion.Sql;

/// <summary>
/// The keys of a set of rows of a record whose key is one column, as <c>Order.ByKeys(ids)</c> creates them for
/// <c>FindManyAsync</c>, <c>FindChildrenAsync</c>, <c>DeleteManyAsync</c> and <c>UpdateManyAsync</c> (ADR-0157). It
/// holds the values it was given rather than a copy of them as keys: on PostgreSQL an array or a <see cref="List{T}"/>
/// of the values is bound as the statement's array parameter as it is, so a statement by a thousand keys copies none of
/// them (ADR-0179). Any other sequence of values is copied into an array once, when the keys are created.
/// </summary>
/// <remarks>
/// The values are read when a statement runs, not when the keys are created: a list changed in between is sent as it is
/// then. The statements take any sequence of keys; this one is the sequence that saves the copies.
/// </remarks>
/// <typeparam name="TKey">The key struct of the record.</typeparam>
public abstract class SqlKeys<TKey> : IReadOnlyList<TKey> where TKey : struct {
    private protected SqlKeys() {
    }

    /// <summary>The number of keys.</summary>
    public abstract int Count { get; }

    /// <summary>The key at <paramref name="index"/>.</summary>
    /// <param name="index">The position of the key.</param>
    public abstract TKey this[int index] { get; }

    /// <summary>
    /// The keys of <paramref name="values"/>, each made by <paramref name="key"/>: an array or a <see cref="List{T}"/> is
    /// kept as it is, any other sequence copied into an array. Called by the generated <c>ByKeys</c>.
    /// </summary>
    /// <param name="values">The values of the key column.</param>
    /// <param name="key">Makes the key of one value; a static lambda, so that it is created once.</param>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static SqlKeys<TKey> Of<TValue>(IEnumerable<TValue> values, Func<TValue, TKey> key) {
        ArgumentNullException.ThrowIfNull(values);
        ArgumentNullException.ThrowIfNull(key);
        if (values is List<TValue> list) return new ValueKeys<TValue>(list, key);

        TValue[] array = values as TValue[] ?? [.. values];
        return new ValueKeys<TValue>(array, key);
    }

    /// <summary>
    /// The values the keys were made of, when they are of <typeparamref name="TValue"/>: an array or a
    /// <see cref="List{T}"/>, which PostgreSQL's provider binds as an array parameter as it is. Called by the generated
    /// statements.
    /// </summary>
    /// <param name="values">The values, or <see langword="null"/> when the keys were not made of values of this type.</param>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public bool TryGetValues<TValue>([NotNullWhen(true)] out IReadOnlyList<TValue>? values) {
        if (this is ValueKeys<TValue> typed) {
            values = typed.Values;
            return true;
        }

        values = null;
        return false;
    }

    /// <inheritdoc />
    public IEnumerator<TKey> GetEnumerator() {
        var count = Count;
        for (var i = 0; i < count; i++) yield return this[i];
    }

    IEnumerator IEnumerable.GetEnumerator() {
        return GetEnumerator();
    }

    /// <summary>Adds the parameters of <paramref name="statement"/>'s expanded list of keys to <paramref name="command"/>.</summary>
    internal void BindList(DbCommand command, SqlKeysStatement<TKey> statement) {
        Bind(command, statement, list: true);
    }

    /// <summary>Adds one array parameter per key column of <paramref name="statement"/> to <paramref name="command"/>.</summary>
    internal void BindArrays(DbCommand command, SqlKeysStatement<TKey> statement) {
        Bind(command, statement, list: false);
    }

    /// <summary>
    /// Hands the keys to the statement's list or array binder as one span: the array they are held in, or, for keys made
    /// of values, a pooled array filled for this call. The binders copy what they need into the parameters and keep no
    /// span, so the pooled array is returned when they are done and a statement over the keys allocates no copy of them.
    /// </summary>
    private protected abstract void Bind(DbCommand command, SqlKeysStatement<TKey> statement, bool list);

    /// <summary>The keys of <paramref name="keys"/>: the instance itself, or any other sequence in an array.</summary>
    internal static SqlKeys<TKey> From(IEnumerable<TKey> keys) {
        ArgumentNullException.ThrowIfNull(keys);
        return keys as SqlKeys<TKey> ?? new ArrayKeys(keys as TKey[] ?? [.. keys]);
    }

    /// <summary>The keys in <paramref name="keys"/>, kept as they are.</summary>
    internal static SqlKeys<TKey> From(TKey[] keys) {
        return new ArrayKeys(keys);
    }

    private sealed class ArrayKeys(TKey[] keys) : SqlKeys<TKey> {
        public override int Count => keys.Length;

        public override TKey this[int index] => keys[index];

        private protected override void Bind(DbCommand command, SqlKeysStatement<TKey> statement, bool list) {
            if (list) statement.BindList(command, keys);
            else statement.BindArrays(command, new ReadOnlySpan<TKey>(keys));
        }
    }

    private sealed class ValueKeys<TValue>(IReadOnlyList<TValue> values, Func<TValue, TKey> key) : SqlKeys<TKey> {
        public IReadOnlyList<TValue> Values => values;

        public override int Count => values.Count;

        public override TKey this[int index] => key(values[index]);

        private protected override void Bind(DbCommand command, SqlKeysStatement<TKey> statement, bool list) {
            // The values are read now, as the statement runs, so a list changed since the keys were made is bound as it is.
            var count = values.Count;
            var buffer = ArrayPool<TKey>.Shared.Rent(count);
            try {
                for (var i = 0; i < count; i++) buffer[i] = key(values[i]);
                var keys = new ReadOnlySpan<TKey>(buffer, 0, count);
                if (list) statement.BindList(command, keys);
                else statement.BindArrays(command, keys);
            }
            finally {
                // A key that holds a reference (a string id) is cleared, so the pool does not keep the value alive.
                ArrayPool<TKey>.Shared.Return(buffer, RuntimeHelpers.IsReferenceOrContainsReferences<TKey>());
            }
        }
    }
}
