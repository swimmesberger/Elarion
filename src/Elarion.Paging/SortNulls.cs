namespace Elarion.Paging;

/// <summary>
/// Where a sort puts the rows whose sort value is <see langword="null"/> (<see cref="SortKeySelector{T}.By{TKey}"/>).
/// </summary>
public enum SortNulls {
    /// <summary>Adds nothing to the order: the database (or LINQ to objects) places the nulls as it does.</summary>
    Default = 0,

    /// <summary>Rows without a value come before every row with one, in both directions.</summary>
    First = 1,

    /// <summary>Rows without a value come after every row with one, in both directions.</summary>
    Last = 2
}
