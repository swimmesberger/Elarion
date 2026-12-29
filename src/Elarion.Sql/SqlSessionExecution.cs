using System.Data;
using System.Data.Common;

namespace Elarion.Sql;

/// <summary>
/// How the tier runs a command of a session: with the session at hand, so the first statement of a transaction takes the
/// transaction's lock timeout with it in one round trip (<see cref="SqlSession.ConnectionToRunAsync"/>).
/// </summary>
/// <remarks>
/// The two halves belong together. Code that takes its connection from <see cref="ConnectionToRunAsync"/> runs every command on it
/// with a method of this class; any other code takes it from <see cref="SettledConnectionAsync"/>, or, outside the tier, from
/// <see cref="ISqlStatementSession.GetConnectionAsync"/>, where the timeout is set already.
/// </remarks>
internal static class SqlSessionExecution {
    /// <summary>The session's connection for a command that runs through this class: the lock timeout may still have to be set.</summary>
    public static ValueTask<DbConnection> ConnectionToRunAsync(
        this ISqlStatementSession session, CancellationToken cancellationToken) {
        return session is SqlSession scoped
            ? scoped.ConnectionToRunAsync(cancellationToken)
            : session.GetConnectionAsync(cancellationToken);
    }

    /// <summary>The session's connection for a command the tier runs in another way, as a <c>COPY</c>: nothing is left to set.</summary>
    public static ValueTask<DbConnection> SettledConnectionAsync(
        this ISqlStatementSession session, CancellationToken cancellationToken) {
        return session is SqlSession scoped
            ? scoped.SettledConnectionAsync(cancellationToken)
            : session.GetConnectionAsync(cancellationToken);
    }

    /// <summary><see cref="SqlCommandExecution.RunReaderAsync(DbCommand, CommandBehavior, CancellationToken)"/> on a session.</summary>
    public static Task<DbDataReader> RunReaderAsync(
        this DbCommand command, ISqlStatementSession? session, CommandBehavior behavior, CancellationToken cancellationToken) {
        SqlPositionalParameters.Apply(command);
        return command.ExecuteReaderAsync(session, behavior, cancellationToken);
    }

    /// <summary><see cref="SqlCommandExecution.RunNonQueryAsync"/> on a session.</summary>
    public static Task<int> RunNonQueryAsync(
        this DbCommand command, ISqlStatementSession? session, CancellationToken cancellationToken) {
        SqlPositionalParameters.Apply(command);
        return command.ExecuteNonQueryAsync(session, cancellationToken);
    }

    /// <summary><see cref="SqlCommandExecution.RunScalarAsync"/> on a session.</summary>
    public static Task<object?> RunScalarAsync(
        this DbCommand command, ISqlStatementSession? session, CancellationToken cancellationToken) {
        SqlPositionalParameters.Apply(command);
        return session is SqlSession { HasLockTimeoutToSet: true } opening
            ? opening.RunFirstAsync(command, static (first, ct) => first.ExecuteScalarAsync(ct),
                static (first, ct) => first.ExecuteScalarAsync(ct), cancellationToken)
            : command.ExecuteScalarAsync(cancellationToken);
    }

    /// <summary><see cref="RunReaderAsync"/> for a command whose parameters are positional already.</summary>
    public static Task<DbDataReader> ExecuteReaderAsync(
        this DbCommand command, ISqlStatementSession? session, CommandBehavior behavior, CancellationToken cancellationToken) {
        return session is SqlSession { HasLockTimeoutToSet: true } opening
            ? ReadFirstAsync(opening, command, behavior, cancellationToken)
            : command.ExecuteReaderAsync(behavior, cancellationToken);
    }

    // Apart, so that only the first statement of a transaction pays for the closure over the behavior.
    private static Task<DbDataReader> ReadFirstAsync(
        SqlSession opening, DbCommand command, CommandBehavior behavior, CancellationToken cancellationToken) {
        return opening.RunFirstAsync(command, (first, ct) => first.ExecuteReaderAsync(behavior, ct),
            (first, ct) => first.ExecuteReaderAsync(behavior, ct), cancellationToken);
    }

    /// <summary><see cref="RunNonQueryAsync"/> for a command whose parameters are positional already.</summary>
    public static Task<int> ExecuteNonQueryAsync(
        this DbCommand command, ISqlStatementSession? session, CancellationToken cancellationToken) {
        return session is SqlSession { HasLockTimeoutToSet: true } opening
            ? opening.RunFirstAsync(command, static (first, ct) => first.ExecuteNonQueryAsync(ct),
                static (first, ct) => first.ExecuteNonQueryAsync(ct), cancellationToken)
            : command.ExecuteNonQueryAsync(cancellationToken);
    }
}
