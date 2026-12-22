namespace Elarion.Abstractions.Pipeline;

/// <summary>
/// Names what excludes a command (ADR-0156): commands that name the same scope and carry the same key run one after
/// another. The pipeline takes the matching transaction-scoped advisory lock as the first statement of the command's
/// unit of work, before the handler runs, and holds it until the transaction ends.
/// </summary>
/// <remarks>
/// <para>
/// The first argument is the scope, which names what is serialized (<c>"settlement"</c>). The members that follow name
/// the members of the request whose values are the keys: <c>[Exclusive("settlement", nameof(Command.SettlementId))]</c>
/// excludes every command of the scope with the same settlement id, and lets commands on other settlements run at
/// the same time. Without a member the scope is one constant key, and every command that names it runs alone:
/// <c>[Exclusive("invoices.numbering")]</c>. Several members are several keys of the scope, each locked; several
/// attributes lock every key of each. All keys of a command are taken in one stable order (ordinal order of
/// <c>scope:key</c>), so two commands that share keys never wait for each other in a circle.
/// </para>
/// <para>
/// A key member is a <see cref="string"/>, a <see cref="Guid"/>, an integral type or an enum, not nullable. The lock
/// is the one of <c>AdvisoryLockKey</c>: <c>hashtextextended('scope:key', 0)</c> on PostgreSQL, the same key a handler
/// or a job takes with <c>sql.AdvisoryLockAsync(scope, key)</c>, so they exclude each other. On SQLite the command's
/// write transaction already holds the database, and nothing more runs. The in-memory unit of work keeps a lock per
/// key, so a handler test without a database still excludes.
/// </para>
/// <para>
/// The wait is bounded by the lock timeout of the command's unit of work (<see cref="TransactionAttribute"/>, five
/// seconds by default); a command that waits longer answers <c>concurrency.locked</c>. The attribute needs a unit of
/// work of the command's own: on a query, a domain-event consumer or a <see cref="NoTransactionAttribute"/> command it is
/// <c>ELTX004</c>. An unusable scope is <c>ELTX005</c>, a member the request does not have <c>ELTX006</c>, a member of
/// a type that cannot be a key <c>ELTX007</c>.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [Operation("settlements.close")]
/// [Exclusive("settlement", nameof(Command.SettlementId))]
/// public sealed class CloseSettlement(ISqlSession sql) : IHandler&lt;CloseSettlement.Command, Result&lt;Unit&gt;&gt; { … }
///
/// [Operation("accounts.transfer")]
/// [Exclusive("account", nameof(Command.From), nameof(Command.To))]
/// public sealed class Transfer(ISqlSession sql) : IHandler&lt;Transfer.Command, Result&lt;Unit&gt;&gt; { … }
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = true)]
public sealed class ExclusiveAttribute : Attribute {
    /// <summary>Excludes every other command that names <paramref name="scope"/> with the same key values.</summary>
    /// <param name="scope">What is serialized; not empty, without <c>:</c>, not starting with the reserved <c>elarion.</c>.</param>
    /// <param name="keyMembers">
    /// The names of the request's members whose values are the keys (<c>nameof(Command.SettlementId)</c>); none for one
    /// constant key.
    /// </param>
    public ExclusiveAttribute(string scope, params string[] keyMembers) {
        Scope = scope;
        KeyMembers = keyMembers;
    }

    /// <summary>What is serialized.</summary>
    public string Scope { get; }

    /// <summary>The names of the request's members whose values are the keys; empty for one constant key.</summary>
    public IReadOnlyList<string> KeyMembers { get; }
}
