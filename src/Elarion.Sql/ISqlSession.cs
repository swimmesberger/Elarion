using System.Data.Common;
using Elarion.Abstractions.MultiTenancy;

namespace Elarion.Sql;

/// <summary>
/// What a statement of the SQL tier runs on: one <see cref="DbConnection"/> and the transaction currently open on it.
/// Every statement method of the tier (<see cref="SqlSessionExtensions">query and execute</see>, the key statements, the
/// archive statements, the locks) takes it, so they run alike on the <see cref="ISqlSession">SQL session</see>, on the
/// <see cref="ISqlOwnStoreSession">catalog session</see> and on a one-shot session. Code does not inject it: it injects
/// the session of the store its data lives in, and the two scoped sessions are types the compiler keeps apart (ADR-0160).
/// </summary>
public interface ISqlStatementSession : IAsyncDisposable {
    /// <summary>
    /// Returns the session's connection, opening it from the underlying data source on first call and returning
    /// the same open connection thereafter so a transaction opened on it stays in effect for the whole scope.
    /// </summary>
    /// <remarks>
    /// Call this before you use <see cref="CurrentTransaction"/> yourself, for a command on its connection or a savepoint with its
    /// <see cref="DbTransaction.SaveAsync"/>: the session brings its settings in line first, as the lock timeout of the transaction and
    /// the tenant of the rows. For a savepoint, <see cref="Abstractions.Pipeline.IUnitOfWorkScope.CreateSavepointAsync"/> does it by itself.
    /// </remarks>
    ValueTask<DbConnection> GetConnectionAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// The transaction currently open on the session's connection, or <see langword="null"/> when no unit of work
    /// is active. The session convenience methods pass it through so statements enlist without the handler
    /// threading a <see cref="DbTransaction"/> by hand.
    /// </summary>
    DbTransaction? CurrentTransaction { get; }

    /// <summary>
    /// The tenant context the session's statements of <see cref="SqlTenantScopedAttribute">[SqlTenantScoped]</see>
    /// records are scoped to (ADR-0190): the scope's <see cref="ITenantContext"/> on the scoped session, the one given to
    /// <see cref="SqlConnectionSessionExtensions.AsSqlSession(DbConnection, DbTransaction?, ITenantContext?, ISqlBatchDriver?)"/>, and
    /// <see langword="null"/> on a one-shot session, where such a statement throws
    /// <see cref="TenantScopeViolationException"/>.
    /// </summary>
    ITenantContext? TenantContext => null;

    /// <summary>
    /// What tells a <see cref="SqlBatch"/> which of its statements are complete, so that it is sent in one round trip: that
    /// of the <see cref="ISqlDatabase"/> the session was opened on. With <see langword="null"/> the statements run one after
    /// another.
    /// </summary>
    ISqlBatchDriver? BatchDriver => null;
}

/// <summary>
/// The scoped SQL session, and the unit of work of the request scope (ADR-0142): one
/// <see cref="DbConnection"/> shared for the lifetime of the scope, plus the transaction currently open on it. A
/// handler injects <see cref="ISqlSession"/> instead of a raw <see cref="DbDataSource"/> so its reads and writes run
/// on the connection and in the transaction the framework <c>TransactionDecorator</c> commits or rolls back. The
/// framework stores run on it, and an EF Core context registered with <c>UseDbContext</c> is created on the same
/// connection and enlists in the same transaction, so all of them commit together.
/// </summary>
/// <remarks>
/// <para>
/// Without a session every convenience call on a <see cref="DbDataSource"/> opens and disposes its own pooled
/// connection, so no transaction can span more than one statement. The session pins a single connection for the
/// scope; the <see cref="SqlSessionExtensions">session convenience methods</see> run against it and enlist
/// <see cref="ISqlStatementSession.CurrentTransaction"/> automatically.
/// </para>
/// <para>
/// The connection is opened lazily on first use and disposed when the scope is disposed. A scope is not
/// thread-safe: one request drives one session on one connection at a time. The session has no commit method: the
/// transaction belongs to the unit of work, which the framework decorators drive through <c>IUnitOfWork</c>.
/// </para>
/// <para>
/// It is the session of the store the application's data lives in: the one database, or on a store per tenant the
/// store of the tenant in scope, where it has no database to open without a tenant (ADR-0160). The catalog is reached
/// through <see cref="ISqlOwnStoreSession"/>, which the compiler does not accept in its place, nor this in the
/// catalog's.
/// </para>
/// </remarks>
public interface ISqlSession : ISqlStatementSession;
