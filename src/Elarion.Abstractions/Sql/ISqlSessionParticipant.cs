using System.Data.Common;

// The contract between the SQL session and a data-access library, in the assembly both sides have (ADR-0305).
// ReSharper disable once CheckNamespace
namespace Elarion.Sql;

/// <summary>
/// A data-access handle of its own that works on the scoped SQL session's connection and follows the session's
/// transaction: an EF Core context created on the session's connection is the case it exists for
/// (<c>AddElarionDbContext</c>). It enlists with <see cref="ISqlSessionEnlistment.Enlist"/>, and the session then
/// tells it when a transaction begins and ends, asks it to write what it holds back before a commit, and reports
/// every savepoint, so the handle commits and rolls back together with every statement on the session (ADR-0142).
/// </summary>
/// <remarks>
/// <para>
/// Only the session opens, commits and rolls back the transaction; a participant never does. The calls arrive in
/// this order for one transaction: <see cref="Join"/>; any number of <see cref="SavepointAsync"/>; for a commit
/// <see cref="FlushAsync"/> and then, after the physical commit, <see cref="LeaveAsync"/> with
/// <see langword="true"/>; for a rollback only <see cref="LeaveAsync"/> with <see langword="false"/>. A nested unit
/// of work (a savepoint) calls <see cref="FlushAsync"/> before it releases its savepoint.
/// </para>
/// <para>
/// A participant enlisted while a transaction is open is joined at once. It stays enlisted for the rest of the
/// scope.
/// </para>
/// </remarks>
public interface ISqlSessionParticipant {
    /// <summary>
    /// The session began <paramref name="transaction"/> on its connection, or the participant enlisted while it was
    /// open. The participant runs its statements in it from now on.
    /// </summary>
    void Join(DbTransaction transaction);

    /// <summary>
    /// The session is about to commit its transaction or to release the savepoint of a nested unit of work: write
    /// what the participant holds back (an EF Core context saves its tracked changes). An exception aborts the
    /// commit.
    /// </summary>
    ValueTask FlushAsync(CancellationToken cancellationToken);

    /// <summary>
    /// The session's transaction ended: committed (<paramref name="committed"/> is <see langword="true"/>) or rolled
    /// back. The participant stops using it.
    /// </summary>
    ValueTask LeaveAsync(bool committed, CancellationToken cancellationToken);

    /// <summary>The session created, rolled back to, or released the savepoint <paramref name="name"/>.</summary>
    ValueTask SavepointAsync(SqlSavepointAction action, string name, CancellationToken cancellationToken);

    /// <summary>
    /// What the participant holds that is not written yet, as a name for an error message (an EF Core context with unsaved
    /// changes answers its type's name), or <see langword="null"/> when it holds nothing. A run with one transaction per
    /// item asks before the first one, because that item would commit it. A cached query asks too, and then runs its
    /// handler, whose reads may contain what is held (ADR-0301). The default holds nothing.
    /// </summary>
    string? PendingChanges => null;

    /// <summary>
    /// Discard what the participant holds from before (an EF Core context forgets the entities it tracks), so the work
    /// that follows reads afresh: the transaction rolled back and the unit of work is about to run again from its first
    /// read (ADR-0147), or a run with one transaction per item starts or ended an item. Called outside a transaction; the
    /// default holds nothing.
    /// </summary>
    ValueTask ResetAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
}

/// <summary>What the session did with a savepoint, as reported to an <see cref="ISqlSessionParticipant"/>.</summary>
public enum SqlSavepointAction {
    /// <summary>The savepoint was created.</summary>
    Created,

    /// <summary>The transaction was rolled back to the savepoint, which stays.</summary>
    RolledBackTo,

    /// <summary>The savepoint was released; its work stays part of the transaction.</summary>
    Released
}

/// <summary>
/// The scoped SQL session as another data-access library sees it: the connection to create its own handle on, and
/// the enlistment that keeps that handle in the session's transaction. Resolved from the request scope; it is the
/// same instance as the scope's <c>ISqlSession</c> and its <c>IUnitOfWork</c>.
/// </summary>
public interface ISqlSessionEnlistment {
    /// <summary>
    /// The session's connection, created on first access and not necessarily open: the session opens it when it
    /// needs it, and a library that opens it itself may close it again outside a transaction. Inside a transaction
    /// it stays open.
    /// </summary>
    DbConnection Connection { get; }

    /// <summary>
    /// Enlists <paramref name="participant"/> for the rest of the scope. When a transaction is open, the participant
    /// joins it before this method returns.
    /// </summary>
    void Enlist(ISqlSessionParticipant participant);

    /// <summary>
    /// Asks every enlisted participant to write what it holds back now, as the session does before a commit: an EF
    /// Core context saves its tracked changes. A store that must see the handler's writes before it writes its own
    /// row (the audit trail, whose change capture runs when a context saves) calls it. Inside a transaction the writes
    /// join it; outside one each participant writes on its own.
    /// </summary>
    ValueTask FlushAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Brings the settings of <see cref="Connection"/> in line with the scope, as the session does before each of its own
    /// statements: it sets <c>elarion.tenant</c> to the scope's tenant (ADR-0190) when the value differs from the one it
    /// set last, and it sends the lock timeout of a transaction that has not sent anything yet. A library that runs a statement on
    /// the connection itself (an EF Core context, through its command interceptor) calls it first, with the connection open.
    /// Changes nothing unless the host enforces tenant rows (<c>SqlTenantRowsSetting</c>) or a timeout is still to be sent.
    /// </summary>
    ValueTask PrepareStatementAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

    /// <summary>The synchronous <see cref="PrepareStatementAsync"/>, for a library's synchronous statements.</summary>
    void PrepareStatement() {
    }

    /// <summary>
    /// The library is about to close <see cref="Connection"/>, which it opened itself outside a transaction: the session
    /// clears the tenant setting it made on it (ADR-0190), so the connection goes back to the pool clean. Changes nothing
    /// unless the host enforces tenant rows.
    /// </summary>
    void ReleaseConnection() {
    }
}
