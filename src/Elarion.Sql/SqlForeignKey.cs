namespace Elarion.Sql;

/// <summary>
/// A foreign key a <see cref="SqlRecordAttribute">[SqlRecord]</see> declares with
/// <see cref="SqlForeignKeyAttribute">[SqlForeignKey]</see> (ADR-0157): the statement that loads the children of a set of
/// parents by the parents' keys, and how a child names its parent. The generator emits one per foreign key, as
/// <c>{Record}.ForeignKeys.{Name}</c>; a handler passes it to
/// <see cref="SqlChildrenExtensions.FindChildrenAsync{TChild, TParent, TParentKey}(ISqlStatementSession, SqlForeignKey{TChild, TParent, TParentKey}, IEnumerable{TParent}, CancellationToken)"/>,
/// or groups children it loaded itself with <see cref="Group"/>.
/// </summary>
/// <typeparam name="TChild">The record that declares the foreign key.</typeparam>
/// <typeparam name="TParent">The record whose key the foreign key holds.</typeparam>
/// <typeparam name="TParentKey">The key struct of <typeparamref name="TParent"/>.</typeparam>
public abstract class SqlForeignKey<TChild, TParent, TParentKey> : SqlKeysStatement<TParentKey>
    where TChild : ISqlRecord<TChild>
    where TParent : ISqlKeyedRecord<TParent, TParentKey>
    where TParentKey : struct {
    /// <summary>Creates the foreign key from its name and its statement's texts.</summary>
    /// <param name="name">The name of the foreign key.</param>
    /// <param name="arrayCommandText">The text with one array parameter per foreign-key column, for PostgreSQL.</param>
    /// <param name="listPrefix">The expanded text up to its list of keys.</param>
    /// <param name="listSuffix">The expanded text after its list of keys.</param>
    /// <param name="columns">The number of foreign-key columns.</param>
    protected SqlForeignKey(string name, string arrayCommandText, string listPrefix, string listSuffix, int columns)
        : base(arrayCommandText, listPrefix, listSuffix, columns) {
        ArgumentException.ThrowIfNullOrEmpty(name);
        Name = name;
    }

    /// <summary>The name of the foreign key: the parent's type name, or the <c>Name</c> its attribute gives.</summary>
    public string Name { get; }

    /// <summary>
    /// The key of the parent <paramref name="child"/> belongs to; <see langword="false"/> when a column of its foreign
    /// key is null, so that it belongs to no parent.
    /// </summary>
    public abstract bool TryGetParentKey(TChild child, out TParentKey parentKey);

    /// <summary>
    /// Groups <paramref name="children"/> by the parent each belongs to, keeping their order within a parent. A child
    /// whose foreign key is null belongs to no parent and is left out. For children a handler loaded with a statement of
    /// its own, such as one that filters or orders them.
    /// </summary>
    public SqlChildren<TParent, TParentKey, TChild> Group(IEnumerable<TChild> children) {
        ArgumentNullException.ThrowIfNull(children);
        var groups = new Dictionary<TParentKey, List<TChild>>();
        var all = new List<TChild>();
        foreach (var child in children) {
            if (!TryGetParentKey(child, out var parentKey)) continue;

            if (!groups.TryGetValue(parentKey, out var group)) groups[parentKey] = group = [];
            group.Add(child);
            all.Add(child);
        }

        return new SqlChildren<TParent, TParentKey, TChild>(groups, all);
    }
}
