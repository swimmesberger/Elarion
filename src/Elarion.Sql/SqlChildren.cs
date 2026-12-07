using System.Collections;

namespace Elarion.Sql;

/// <summary>
/// The children of a set of parents, grouped by parent (ADR-0157): what
/// <see cref="SqlChildrenExtensions.FindChildrenAsync{TChild, TParent, TParentKey}(ISqlStatementSession, SqlForeignKey{TChild, TParent, TParentKey}, IEnumerable{TParent}, CancellationToken)"/>
/// and <see cref="SqlForeignKey{TChild, TParent, TParentKey}.Group"/> answer. Enumerating it yields every child, in the
/// order loaded.
/// </summary>
/// <typeparam name="TParent">The parent record.</typeparam>
/// <typeparam name="TParentKey">The parent's key struct.</typeparam>
/// <typeparam name="TChild">The child record.</typeparam>
public sealed class SqlChildren<TParent, TParentKey, TChild> : IReadOnlyCollection<TChild>
    where TParent : ISqlKeyedRecord<TParent, TParentKey>
    where TParentKey : struct {
    private readonly Dictionary<TParentKey, List<TChild>> _groups;
    private readonly List<TChild> _all;

    internal SqlChildren(Dictionary<TParentKey, List<TChild>> groups, List<TChild> all) {
        _groups = groups;
        _all = all;
    }

    /// <summary>The number of children, of every parent.</summary>
    public int Count => _all.Count;

    /// <summary>The children of <paramref name="parent"/>, in the order loaded; empty when it has none.</summary>
    public IReadOnlyList<TChild> Of(TParent parent) {
        ArgumentNullException.ThrowIfNull(parent);
        return Of(TParent.KeyOf(parent));
    }

    /// <summary>The children of the parent with <paramref name="parentKey"/>, in the order loaded; empty when it has none.</summary>
    public IReadOnlyList<TChild> Of(TParentKey parentKey) {
        return _groups.TryGetValue(parentKey, out var children) ? children : [];
    }

    /// <inheritdoc />
    public IEnumerator<TChild> GetEnumerator() {
        return _all.GetEnumerator();
    }

    IEnumerator IEnumerable.GetEnumerator() {
        return GetEnumerator();
    }
}
