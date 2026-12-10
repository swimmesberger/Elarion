namespace Elarion.Abstractions.Pipeline;

/// <summary>
/// The four ways a correct command loses to another one running at the same time: the framework's words for these
/// failures on every database (ADR-0138). An <see cref="IConcurrencyFailureClassifier"/> says which one an exception
/// is; the owner of a command's unit of work answers each with a conflict.
/// </summary>
/// <remarks>
/// <list type="table">
/// <listheader><term>Kind</term><description>Code of the default answer, and what the caller does</description></listheader>
/// <item><term><see cref="StaleRow"/></term><description><see cref="ErrorCodes.ConcurrencyConflict"/>: reload and decide again.</description></item>
/// <item><term><see cref="SerializationFailure"/>, <see cref="Deadlock"/></term><description><see cref="ErrorCodes.ConcurrencyContended"/>: send the request again.</description></item>
/// <item><term><see cref="LockNotAvailable"/></term><description><see cref="ErrorCodes.ConcurrencyLocked"/>: send the request again, later.</description></item>
/// </list>
/// </remarks>
public enum ConcurrencyFailureKind {
    /// <summary>
    /// The row a command read was changed or removed by another command before it saved: EF Core's
    /// <c>DbUpdateConcurrencyException</c>. On the EF tier a missing row looks the same.
    /// </summary>
    StaleRow,

    /// <summary>The database aborted the transaction because it could not order it with a concurrent one (SQLSTATE <c>40001</c>).</summary>
    SerializationFailure,

    /// <summary>The database ended the transaction as the victim of a deadlock (SQLSTATE <c>40P01</c>).</summary>
    Deadlock,

    /// <summary>
    /// A lock was not available in time: a lock timeout or <c>NOWAIT</c> (SQLSTATE <c>55P03</c>), or a busy or locked
    /// SQLite database.
    /// </summary>
    LockNotAvailable
}
