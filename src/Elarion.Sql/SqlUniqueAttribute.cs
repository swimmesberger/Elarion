namespace Elarion.Sql;

/// <summary>
/// Maps a unique constraint or unique index of a <see cref="SqlRecordAttribute">[SqlRecord]</see> type's table to a
/// declared error (ADR-0173): the writes that send a whole row (<c>InsertAsync</c>, <c>UpsertAsync</c>,
/// <c>UpdateAsync(row)</c>, <c>OverwriteAsync</c>, <c>InsertOrGetAsync</c>) answer a violation of
/// <see cref="Constraint"/> with an <see cref="Error"/> built from the row, as a case of a
/// <c>Result&lt;T, TError…&gt;</c>, instead of throwing.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Error"/> is a type marked <c>[DeclaredError]</c>. The generator builds it from the row: each parameter of
/// its constructor, and each required property, takes the record's property of the same name (case ignored) and a
/// compatible type; a parameterless constructor needs none. A record maps at most six constraints, each once, each to
/// its own error type (<c>ELSQL060</c>). The schema snapshot checks that the table has the constraint
/// (<c>ELSQL061</c>, <c>ELSQL062</c>).
/// </para>
/// <para>
/// A violation of a constraint the record does not map, and every violation of a write that sends no whole row (a
/// partial update, <c>InsertManyAsync</c>, <c>CopyInAsync</c>), still throws the provider's exception. On PostgreSQL,
/// inside a transaction, the statement runs behind a savepoint in the same round trip, so the transaction stays usable
/// after a mapped violation. On SQLite the constraint is named by its index: a <c>UNIQUE</c> table constraint gets an
/// automatic name (<c>sqlite_autoindex_…</c>), so declare the index with <c>CREATE UNIQUE INDEX name</c> to map it, and
/// a primary key over the rowid has no index to name.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [DeclaredError("clients.email_taken", ErrorKind.Conflict, Message = "The e-mail address is taken.")]
/// public sealed partial record ClientEmailTaken(string Email);
///
/// [SqlRecord("clients")]
/// [SqlUnique("ux_clients_email", typeof(ClientEmailTaken))]
/// public sealed partial record ClientRow([property: SqlKey] Guid Id, string Email, string Name);
///
/// Result&lt;ClientRow, ClientEmailTaken&gt; stored = await db.InsertAsync(row, ct);
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = true, Inherited = false)]
public sealed class SqlUniqueAttribute : Attribute {
    /// <summary>Maps the constraint or unique index <paramref name="constraint"/> to the declared error <paramref name="error"/>.</summary>
    /// <param name="constraint">The name of the unique constraint or unique index, as the database knows it.</param>
    /// <param name="error">The declared error a violation answers, built from the row.</param>
    public SqlUniqueAttribute(string constraint, Type error) {
        Constraint = constraint;
        Error = error;
    }

    /// <summary>The name of the unique constraint or unique index.</summary>
    public string Constraint { get; }

    /// <summary>The declared error a violation answers.</summary>
    public Type Error { get; }
}
