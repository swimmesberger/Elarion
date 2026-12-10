namespace Elarion.Sql;

/// <summary>
/// The database role the statements of the scoped SQL session take on for the code that runs now (ADR-0172). A host
/// that enforces module boundaries in the database registers one (PostgreSQL: <c>UsePostgreSql(…).EnforceModuleBoundaries()</c>);
/// the session then brings its connection's role in line with it before each statement: with <c>SET LOCAL ROLE</c> inside
/// a transaction, so the role ends with it, and with <c>SET ROLE</c> outside one, reset with <c>RESET ROLE</c> before the
/// connection goes back to the pool. The one-shot sessions the framework's database handles open
/// (<see cref="SqlDatabaseExtensions.OpenSessionAsync"/>, <see cref="SqlDatabaseExtensions.BeginTransactionAsync(ISqlDatabase, System.Data.IsolationLevel?, CancellationToken)"/>
/// and their catalog counterparts) switch the same way. Without one the session switches nothing.
/// </summary>
/// <remarks>
/// <para>
/// The answer must be cheap: the session asks before every statement. One connection serves every module; the roles are
/// switched per transaction, not per pool.
/// </para>
/// <para>
/// An implementation that enforces a boundary fails closed: it names a role for code outside every module too (the
/// PostgreSQL one names the application's role), so no statement runs with the login's own privileges, whatever they are.
/// </para>
/// </remarks>
public interface ISqlSessionRoles {
    /// <summary>
    /// The role the code that runs now takes on, as a quoted SQL identifier, or <see langword="null"/> to run with the
    /// login's own privileges. The PostgreSQL implementation never answers <see langword="null"/>: code in no module runs
    /// as the application's role.
    /// </summary>
    string? CurrentRole();
}
