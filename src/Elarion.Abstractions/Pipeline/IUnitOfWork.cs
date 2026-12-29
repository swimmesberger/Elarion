namespace Elarion.Abstractions.Pipeline;

/// <summary>
/// Options for opening a unit-of-work scope via <see cref="IUnitOfWork.BeginAsync"/>.
/// </summary>
public readonly record struct UnitOfWorkOptions {
    /// <summary>
    /// Optional maximum time to wait when acquiring a database lock inside the scope. When set, a backend
    /// that supports it (PostgreSQL <c>lock_timeout</c>) aborts a blocked statement instead of waiting
    /// indefinitely — this is how idempotency turns a concurrent in-flight duplicate into a fast 409 rather
    /// than a blocking wait. Backends without lock-timeout support ignore it.
    /// </summary>
    public TimeSpan? LockTimeout { get; init; }

    /// <summary>
    /// Optional isolation level of the transaction; <see langword="null"/> keeps the provider's default. A scope that
    /// joins an ambient transaction cannot change its level: an implementation throws
    /// <see cref="InvalidOperationException"/> when the requested level differs from the ambient one. Backends without
    /// transactions ignore it.
    /// </summary>
    public System.Data.IsolationLevel? IsolationLevel { get; init; }

    /// <summary>The default options (no lock timeout, the provider's isolation level).</summary>
    public static UnitOfWorkOptions Default => default;
}

/// <summary>
/// A transport- and provider-neutral unit-of-work boundary. Implementations open a backend transaction so a
/// decorator (the framework <c>TransactionDecorator&lt;TRequest, TResponse&gt;</c> or the idempotency
/// decorator) can wrap a handler in one atomic commit/rollback, without depending on EF Core directly.
/// </summary>
/// <remarks>
/// The implementation is the scoped SQL session of <c>Elarion.Sql</c>, (ADR-0142): it owns the connection and
/// the transaction, and an EF Core context registered with <c>UseDbContext</c> enlists in it.
/// Core ships a no-op in-memory implementation for dev/test.
/// </remarks>
public interface IUnitOfWork {
    /// <summary>
    /// Whether <see cref="IUnitOfWorkScope.RollbackAsync"/> really discards the scope's writes. A feature that relies
    /// on the rollback for correctness, rather than only for cleanup, checks it first: a previewable command
    /// (<c>IPreviewableRequest</c>) refuses to preview without it instead of committing what it reports as a preview.
    /// </summary>
    /// <remarks>
    /// Fail-closed: the default is <see langword="false"/>, so an implementation claims the capability explicitly. The
    /// SQL session returns <see langword="true"/>; the in-memory (no-op) default does not.
    /// </remarks>
    bool SupportsRollback => false;

    /// <summary>
    /// Whether a unit of work is open in this scope, so that waiting now would hold its transaction. Something that waits for
    /// somebody outside asks it first and refuses (a client call, <c>IClientCalls</c>).
    /// </summary>
    /// <remarks>The default is <see langword="false"/>: an implementation without transactions has none to hold.</remarks>
    bool IsOpen => false;

    /// <summary>
    /// Whether a data-access handle of the scope holds changes it has not written yet, such as an EF Core context with changed
    /// entities. What the scope reads then may contain them, so a cached query is not answered from the cache nor kept (ADR-0301).
    /// </summary>
    /// <remarks>The default is <see langword="false"/>: an implementation without such handles holds nothing back.</remarks>
    bool HasPendingChanges => false;

    /// <summary>Opens a new unit-of-work scope.</summary>
    ValueTask<IUnitOfWorkScope> BeginAsync(UnitOfWorkOptions options, CancellationToken ct);

    /// <summary>
    /// Discards what the scope's data-access handles still hold from a unit of work that rolled back, so that it can run
    /// again from its first read (ADR-0147): the SQL session asks its participants, and an EF Core context forgets the
    /// entities it tracked. Called by the owner of a command's unit of work between the rollback of an aborted
    /// transaction and the next run; the default holds nothing.
    /// </summary>
    ValueTask ResetAsync(CancellationToken ct) => ValueTask.CompletedTask;

    /// <summary>
    /// Takes the transaction-scoped advisory locks on <paramref name="keys"/>, in the order given, in the open unit of
    /// work, and holds them until its transaction ends (ADR-0156). The exclusive stage of a command calls it as the
    /// first statement of the command's unit of work; a handler locks through its session instead
    /// (<c>sql.AdvisoryLockAsync</c>).
    /// </summary>
    /// <param name="keys">
    /// The texts of the keys, as <c>AdvisoryLockKey.Text</c> builds them (<c>scope:key</c>); the caller orders them and
    /// removes duplicates, so two units of work that share keys take them in the same order.
    /// </param>
    /// <param name="lockTimeout">
    /// How long to wait for these locks only, after which the wait fails as <c>concurrency.locked</c>;
    /// <see cref="TimeSpan.Zero"/> waits without a limit. <see langword="null"/> waits as long as the transaction's own
    /// lock timeout allows. The transaction's own setting is unchanged afterwards.
    /// </param>
    /// <param name="ct">Cancels the wait.</param>
    /// <remarks>
    /// Fail-closed: the default throws <see cref="NotSupportedException"/>, so a unit of work that cannot exclude never
    /// lets an exclusive command run unexcluded. The SQL session takes <c>pg_advisory_xact_lock</c> on PostgreSQL and
    /// nothing more on SQLite, whose write transaction already holds the database; it refuses outside a transaction. The
    /// in-memory unit of work keeps a lock per key for as long as its outermost scope is open.
    /// </remarks>
    /// <exception cref="InvalidOperationException">No unit of work is open.</exception>
    /// <exception cref="NotSupportedException">The unit of work cannot take such locks.</exception>
    ValueTask AdvisoryLockAsync(IReadOnlyList<string> keys, TimeSpan? lockTimeout, CancellationToken ct) =>
        throw new NotSupportedException(
            $"The unit of work '{GetType().FullName}' cannot take advisory locks, so it cannot run an [Exclusive] " +
            "command. Register a database for the SQL session (AddElarionPostgreSql, AddElarionSqlite).");
}

/// <summary>
/// An open unit-of-work scope. Dispose without an explicit commit rolls back.
/// </summary>
public interface IUnitOfWorkScope : IAsyncDisposable {
    /// <summary>
    /// Whether this scope began the transaction, rather than joining an open one with a savepoint. Only the owner of a
    /// transaction may run it again after the database aborted it (ADR-0147): a joined scope's reads belong to the outer
    /// transaction, so the owner repeats the whole of it. Fail-closed: the default is <see langword="false"/>, so a unit
    /// of work that does not say so is never run again. The SQL session's root scope returns <see langword="true"/>.
    /// </summary>
    bool OwnsTransaction => false;

    /// <summary>
    /// Whether a rollback of this scope takes back what was written in it, asked where the unit of work itself rolls back
    /// (<see cref="IUnitOfWork.SupportsRollback"/>). A scope that began without a transaction answers
    /// <see langword="false"/>: that of the SQL session in no tenant or in the system scope, under a store per tenant,
    /// where the scope has no database. A preview asks it before it runs the handler.
    /// </summary>
    bool RollsBack => true;

    /// <summary>
    /// Commits all work done in the scope. The SQL session first saves the tracked changes of every enlisted EF Core
    /// context, so a handler that forgot to save still persists its writes atomically with the transaction (a no-op
    /// when the handler already saved).
    /// </summary>
    ValueTask CommitAsync(CancellationToken ct);

    /// <summary>Rolls back all work done in the scope.</summary>
    ValueTask RollbackAsync(CancellationToken ct);

    /// <summary>
    /// Establishes a savepoint the scope can later roll back to. Used by the opt-in
    /// idempotency "store definitive failures" path to discard the handler's business writes while keeping
    /// the idempotency-key row (inserted before the savepoint). Backends without savepoint support may no-op.
    /// </summary>
    ValueTask CreateSavepointAsync(string name, CancellationToken ct);

    /// <summary>Rolls the scope back to a previously established <paramref name="name"/> savepoint.</summary>
    ValueTask RollbackToSavepointAsync(string name, CancellationToken ct);
}
