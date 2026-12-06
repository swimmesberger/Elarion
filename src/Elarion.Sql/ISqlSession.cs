using System.Data.Common;

namespace Elarion.Sql;

/// <summary>
/// The scoped SQL session, and the unit of work of the request scope on both host tiers (ADR-0142): one
/// <see cref="DbConnection"/> shared for the lifetime of the scope, plus the transaction currently open on it. A
/// handler injects <see cref="ISqlSession"/> instead of a raw <see cref="DbDataSource"/> so its reads and writes run
/// on the connection and in the transaction the framework <c>TransactionDecorator</c> commits or rolls back. On a
/// host with EF Core, the contexts registered with <c>AddElarionDbContext</c> are created on the same connection and
/// enlist in the same transaction, so a handler on a context, a handler on the session and the framework stores
/// commit together.
/// </summary>
/// <remarks>
/// <para>
/// Without a session every convenience call on a <see cref="DbDataSource"/> opens and disposes its own pooled
/// connection, so no transaction can span more than one statement. The session pins a single connection for the
/// scope; the <see cref="SqlSessionExtensions">session convenience methods</see> run against it and enlist
/// <see cref="CurrentTransaction"/> automatically.
/// </para>
/// <para>
/// The connection is opened lazily on first use and disposed when the scope is disposed. A scope is not
/// thread-safe: one request drives one session on one connection at a time. The session has no commit method: the
/// transaction belongs to the unit of work, which the framework decorators drive through <c>IUnitOfWork</c>.
/// </para>
/// </remarks>
public interface ISqlSession : IAsyncDisposable {
    /// <summary>
    /// Returns the session's connection, opening it from the underlying data source on first call and returning
    /// the same open connection thereafter so a transaction opened on it stays in effect for the whole scope.
    /// </summary>
    ValueTask<DbConnection> GetConnectionAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// The transaction currently open on the session's connection, or <see langword="null"/> when no unit of work
    /// is active. The session convenience methods pass it through so statements enlist without the handler
    /// threading a <see cref="DbTransaction"/> by hand.
    /// </summary>
    DbTransaction? CurrentTransaction { get; }
}
