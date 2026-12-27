using System.Data;

namespace Elarion.Abstractions.Pipeline;

/// <summary>
/// Declares what a command says about its unit of work (ADR-0147): the isolation level of its transaction, how long a
/// statement in it may wait for a lock, and how often the transaction runs again when the database aborts it.
/// </summary>
/// <remarks>
/// <para>
/// Every command runs in a transaction without a declaration (the transaction stage, ADR-0146), at the provider's
/// default isolation level (<c>READ COMMITTED</c> on PostgreSQL), with the host's lock timeout and, after a
/// serialization failure or a deadlock, up to two more runs. The attribute changes what it names and leaves the rest
/// at the host's defaults. It also applies to the unit of work of an <c>[Idempotent]</c> command, whose idempotency stage
/// owns the transaction; there the lock timeout is the claim's own (<c>ELTX003</c>). On an integration-event consumer it
/// applies as on a command where the job store delivers the event, and as under idempotency where the inbox does.
/// </para>
/// <para>
/// A nested handler joins the outer transaction with a savepoint: it cannot change the level (a different one throws)
/// and is never run again by itself; the outermost owner runs the whole transaction again. A handler without a unit of
/// work of its own (a query, a domain-event consumer, a <see cref="NoTransactionAttribute"/> command) cannot declare
/// one (<c>ELTX001</c>).
/// </para>
/// </remarks>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class TransactionAttribute : Attribute {
    /// <summary>Keeps the provider's default isolation level.</summary>
    public TransactionAttribute() { }

    /// <summary>Opens the transaction at <paramref name="isolationLevel"/> instead of the provider's default.</summary>
    /// <param name="isolationLevel">The isolation level of the transaction.</param>
    public TransactionAttribute(IsolationLevel isolationLevel) {
        IsolationLevel = isolationLevel;
    }

    /// <summary>The isolation level, or <see langword="null"/> for the provider's default.</summary>
    public IsolationLevel? IsolationLevel { get; }

    /// <summary>
    /// How long a statement of the transaction may wait for a lock before it fails as <c>concurrency.locked</c>: a whole
    /// number with the unit <c>ms</c>, <c>s</c> or <c>min</c> (<c>"500ms"</c>, <c>"2s"</c>), or <c>"0"</c> to wait
    /// without a limit. <see langword="null"/> keeps the host's default. Checked at build time (<c>ELTX002</c>).
    /// </summary>
    public string? LockTimeout { get; set; }

    /// <summary>
    /// How many times the transaction runs again after the database aborted it (a serialization failure or a
    /// deadlock); <c>0</c> answers <c>concurrency.contended</c> at once. A negative value, the default, keeps the
    /// host's (two, so three runs in all).
    /// </summary>
    public int Retries { get; set; } = -1;
}
