namespace Elarion.Abstractions.Coordination;

/// <summary>
/// How strongly a row lock holds a row until the transaction ends: the four PostgreSQL row-lock strengths, strongest
/// first. The same enum serves the find by key of the SQL session (<c>FindAsync(Order.ByKey(id), mode)</c>) and the
/// EF Core helper (<c>db.LockRowAsync&lt;T&gt;(id, mode)</c>).
/// </summary>
/// <remarks>
/// <para>
/// Pick deliberately. <see cref="NoKeyUpdate"/> is what an <c>UPDATE</c> of the row takes by itself, and is the one to
/// hold before changing a row. <see cref="Update"/> also makes every insert of a row that references this one (a
/// foreign key) wait, and is for a delete or a change of the key.
/// </para>
/// <para>
/// On SQLite every mode means the same: the command's transaction already holds the database's one write lock, which
/// excludes every other writer, so the row is held at least as strongly as asked (ADR-0151).
/// </para>
/// </remarks>
public enum RowLockMode {
    /// <summary>
    /// <c>FOR UPDATE</c>: excludes every other lock on the row, including the <c>FOR KEY SHARE</c> PostgreSQL takes
    /// while another transaction inserts a row referencing it — for a delete, a change of the key, or a lock that must
    /// make such an insert wait.
    /// </summary>
    Update,

    /// <summary>
    /// <c>FOR NO KEY UPDATE</c>: serializes writers of the row itself, but a concurrent insert of a referencing row
    /// does not wait. What an update of the row takes by itself.
    /// </summary>
    NoKeyUpdate,

    /// <summary><c>FOR SHARE</c>: concurrent readers that also share-lock proceed; writers wait.</summary>
    Share,

    /// <summary><c>FOR KEY SHARE</c>: only a change of the row's key (or its deletion) waits.</summary>
    KeyShare
}
