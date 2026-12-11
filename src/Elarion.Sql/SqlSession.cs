using System.Data;
using System.Data.Common;
using System.Globalization;
using Elarion.Abstractions.MultiTenancy;
using Elarion.Abstractions.Pipeline;

namespace Elarion.Sql;

/// <summary>
/// The scoped SQL session, and the scope's unit of work (ADR-0142): it pins one pooled connection, from the data
/// source the <see cref="ISqlDatabase"/> hands out for the scope, and owns the transaction on it. The scope's
/// <see cref="ISqlSession"/>, <see cref="ISqlSessionEnlistment"/> and <see cref="IUnitOfWork"/> are this one
/// instance, so the framework transaction and idempotency decorators, a handler's statements and every enlisted
/// participant (an EF Core context on the same connection) act on one connection and one transaction.
/// </summary>
/// <remarks>
/// <para>
/// There is no change tracker here: a statement on the session has executed by the time a commit runs, so a commit
/// first asks the enlisted participants to write what they hold back and then commits. A rollback discards the
/// session's statements and every participant's alike.
/// </para>
/// <para>
/// A unit of work begun while one is open <b>joins</b> it: when a transactional command invokes another through
/// <c>IHandlerSender</c> on the same scope, the inner <see cref="BeginAsync"/> returns a savepoint-backed nested
/// scope (savepoint on begin, release on commit, roll back to the savepoint on rollback). PostgreSQL forbids a second
/// physical transaction on one connection, and the outer scope owns the real commit.
/// </para>
/// <para>
/// <see cref="UnitOfWorkOptions.LockTimeout"/> is applied with <c>SET LOCAL lock_timeout</c> on Npgsql connections
/// only (detected by connection type, because this package takes no Npgsql dependency); other providers have no
/// such setting and ignore it.
/// </para>
/// <para>
/// The same class is the scope's <see cref="ISqlCatalogSession"/>: on a host with one database the catalog is that
/// database and the session is one instance; on a store per tenant the catalog's session is a second instance over the
/// catalog's database, which no decorator drives, so its statements commit on their own (ADR-0160).
/// </para>
/// <para>
/// The session asks the <see cref="ISqlDatabase"/> for its data source again on every use and refuses a different one:
/// a database that routes per scope (the tenant in scope) is then asked each time, and a scope that changed its tenant
/// after its first statement fails instead of running on the first tenant's store.
/// </para>
/// <para>
/// With <see cref="ISqlSessionRoles"/> (a host that enforces module boundaries, ADR-0172) the session brings the role of
/// its connection in line with the code that runs now before each statement it hands the connection out for: inside a
/// transaction with <c>SET LOCAL ROLE</c>, which a rollback to a savepoint takes back and the end of the transaction
/// ends, and outside one with <c>SET ROLE</c>, reset before the connection is closed. A nested unit of work that took on
/// another module's role puts the outer one back when it commits.
/// </para>
/// <para>
/// With <see cref="SqlTenantRowsSetting"/> (a PostgreSQL host that enforces tenant rows, ADR-0190) the session sets
/// <c>elarion.tenant</c> to the tenant of <paramref name="tenant"/> the same way: with <c>set_config</c> when it differs
/// from the value it last set on the connection, again after a rollback took that back, and empty before the connection
/// goes back to the pool.
/// </para>
/// </remarks>
internal sealed class SqlSession(
    ISqlDatabase database,
    ISqlSessionRoles? roles = null,
    ITenantContext? tenant = null,
    SqlTenantRowsSetting? tenantRows = null)
    : ISqlSession, ISqlCatalogSession, ISqlSessionEnlistment, IUnitOfWork {
    private DbConnection? _connection;
    private DbDataSource? _dataSource;
    private List<ISqlSessionParticipant>? _participants;

    // The role in force on the connection outside a transaction (SET ROLE), and inside the open transaction (SET LOCAL
    // ROLE over it); null is the login's own. Only tracked with roles.
    private string? _sessionRole;
    private string? _transactionRole;

    // The role in force when each savepoint a scope created by name was set: rolling back to it takes the role back too.
    private Dictionary<string, string?>? _savepointRoles;

    // The value of elarion.tenant this session last set on the connection, or null when it is not known: never set, or
    // taken back by a rollback or the connection's return to the pool. Only tracked with tenantRows.
    private string? _tenantSetting;

    // Monotonic per-scope counter so nested savepoint names never collide when a command chain nests more than one
    // level deep.
    private int _nestingDepth;

    /// <inheritdoc />
    public DbTransaction? CurrentTransaction { get; private set; }

    /// <inheritdoc />
    public ITenantContext? TenantContext => tenant;

    /// <summary>The SQLite transaction this session began deferred, without the write lock; see <see cref="BeginAsync"/>.</summary>
    internal DbTransaction? DeferredSqliteTransaction { get; private set; }

    /// <inheritdoc />
    /// <remarks>A real database transaction: rolling back (or back to a savepoint) discards the scope's writes.</remarks>
    public bool SupportsRollback => true;

    /// <inheritdoc />
    public DbConnection Connection {
        get {
            var dataSource = database.GetDataSource();
            if (_connection is null) {
                _dataSource = dataSource;
                _connection = dataSource.CreateConnection();
                // A closed connection goes back to the pool, whose reset ends a role set on it: whoever closed it (a
                // participant that opened it itself), the next open starts from the login's own role.
                if (roles is not null || tenantRows is not null) _connection.StateChange += OnStateChange;
                return _connection;
            }

            if (!ReferenceEquals(dataSource, _dataSource))
                throw new InvalidOperationException(
                    "The database of the scope's SQL session changed after its first statement: a session belongs to one " +
                    "database for the whole scope. Work in another tenant runs in a scope of its own.");
            return _connection;
        }
    }

    /// <inheritdoc />
    public async ValueTask<DbConnection> GetConnectionAsync(CancellationToken cancellationToken = default) {
        var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        if (roles is not null) await ApplyRoleAsync(connection, cancellationToken).ConfigureAwait(false);
        if (tenantRows is not null) await ApplyTenantAsync(connection, cancellationToken).ConfigureAwait(false);
        return connection;
    }

    /// <inheritdoc />
    public async ValueTask PrepareStatementAsync(CancellationToken cancellationToken = default) {
        if (_connection is not { State: ConnectionState.Open } connection) return;

        if (roles is not null) await ApplyRoleAsync(connection, cancellationToken).ConfigureAwait(false);
        if (tenantRows is not null) await ApplyTenantAsync(connection, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void PrepareStatement() {
        if (_connection is not { State: ConnectionState.Open } connection) return;

        if (roles is not null) {
            var role = roles.CurrentRole();
            if (RoleStatement(role) is { } statement) {
                Execute(connection, statement);
                Applied(role);
            }
        }

        if (tenantRows is not null) {
            var value = TenantValue();
            if (!string.Equals(value, _tenantSetting, StringComparison.Ordinal)) {
                using var command = SqlTenantRowsSetting.CreateCommand(connection, CurrentTransaction, value);
                SqlPositionalParameters.Apply(command);
                command.ExecuteNonQuery();
                _tenantSetting = value;
            }
        }
    }

    /// <inheritdoc />
    public void ReleaseConnection() {
        if (CurrentTransaction is not null || _connection is not { State: ConnectionState.Open } connection) return;

        if (roles is not null && _sessionRole is not null) {
            Execute(connection, "RESET ROLE");
            _sessionRole = null;
        }

        if (tenantRows is not null && !string.IsNullOrEmpty(_tenantSetting)) {
            using var command = SqlTenantRowsSetting.CreateCommand(connection, null, "");
            SqlPositionalParameters.Apply(command);
            command.ExecuteNonQuery();
            _tenantSetting = "";
        }
    }

    // The value elarion.tenant takes for the code that runs now: '*' in the system scope, the tenant, else empty.
    private string TenantValue() {
        return SqlTenantRowsSetting.ValueOf(tenant);
    }

    // Sets elarion.tenant on the connection when the value differs from the one this session set last.
    private async ValueTask ApplyTenantAsync(DbConnection connection, CancellationToken cancellationToken) {
        var value = TenantValue();
        if (string.Equals(value, _tenantSetting, StringComparison.Ordinal)) return;

        var command = SqlTenantRowsSetting.CreateCommand(connection, CurrentTransaction, value);
        await using (command.ConfigureAwait(false)) {
            await command.RunNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        _tenantSetting = value;
    }

    private async ValueTask<DbConnection> OpenAsync(CancellationToken cancellationToken) {
        // One connection object for the scope. It is opened here when it is not open: a participant that opened it
        // itself outside a transaction may have closed it again, which returns it to the pool and is harmless.
        var connection = Connection;
        if (connection.State == ConnectionState.Open) return connection;

        if (connection.State == ConnectionState.Broken) await connection.CloseAsync().ConfigureAwait(false);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }

    private void OnStateChange(object sender, StateChangeEventArgs e) {
        if (e.CurrentState is not (ConnectionState.Closed or ConnectionState.Broken)) return;

        _sessionRole = null;
        _tenantSetting = null;
    }

    // Brings the connection's role in line with the code that runs now, with one statement when it differs.
    private async ValueTask ApplyRoleAsync(DbConnection connection, CancellationToken cancellationToken) {
        var role = roles!.CurrentRole();
        if (RoleStatement(role) is not { } statement) return;

        await SqlSessionRoleStatements.ExecuteAsync(connection, CurrentTransaction, statement, cancellationToken)
            .ConfigureAwait(false);
        Applied(role);
    }

    // The statement that switches to role, or null when it is in force already. Inside a transaction SET LOCAL, which
    // the end of the transaction takes back; outside one SET ROLE, which stays on the connection until it is reset.
    private string? RoleStatement(string? role) {
        return CurrentTransaction is not null
            ? SqlSessionRoleStatements.Switch(role, _transactionRole, true)
            : SqlSessionRoleStatements.Switch(role, _sessionRole, false);
    }

    // Recorded once the statement succeeded: a failed SET leaves the connection where it was.
    private void Applied(string? role) {
        if (CurrentTransaction is not null) _transactionRole = role;
        else _sessionRole = role;
    }

    private void Execute(DbConnection connection, string statement) {
        using var command = connection.CreateCommand();
        command.Transaction = CurrentTransaction;
        command.CommandText = statement;
        command.ExecuteNonQuery();
    }

    // Inside the open transaction: puts role back as the transaction's role, after a nested unit of work took on another.
    private async ValueTask RestoreTransactionRoleAsync(DbConnection connection, string? role, CancellationToken ct) {
        if (roles is null || CurrentTransaction is null || string.Equals(role, _transactionRole, StringComparison.Ordinal))
            return;

        _transactionRole = role;
        var command = connection.CreateCommand();
        await using (command.ConfigureAwait(false)) {
            command.Transaction = CurrentTransaction;
            command.CommandText = role is null ? "SET LOCAL ROLE NONE" : "SET LOCAL ROLE " + role;
            await command.RunNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public void Enlist(ISqlSessionParticipant participant) {
        ArgumentNullException.ThrowIfNull(participant);

        (_participants ??= []).Add(participant);
        if (CurrentTransaction is { } transaction) participant.Join(transaction);
    }

    /// <inheritdoc />
    public async ValueTask<IUnitOfWorkScope> BeginAsync(UnitOfWorkOptions options, CancellationToken ct) {
        // Opened without its role: a root transaction takes on its role with SET LOCAL, a nested one after its savepoint.
        var connection = await OpenAsync(ct).ConfigureAwait(false);

        if (CurrentTransaction is { } ambient) {
            // The level of a running transaction cannot change: refuse a different one instead of running weaker
            // (or stronger) than the joining handler declared (ADR-0123).
            if (options.IsolationLevel is { } requested && requested != ambient.IsolationLevel)
                throw new InvalidOperationException(
                    $"A unit of work asked for isolation level {requested}, but it joins an open transaction at " +
                    $"{ambient.IsolationLevel}. Declare the level on the outermost handler.");

            var savepoint = "elarion_uow_nested_" + Interlocked.Increment(ref _nestingDepth)
                .ToString(CultureInfo.InvariantCulture);
            await ambient.SaveAsync(savepoint, ct).ConfigureAwait(false);
            await NotifySavepointAsync(SqlSavepointAction.Created, savepoint, ct).ConfigureAwait(false);

            string? restoreLockTimeout = null;
            if (options.LockTimeout is { } nestedLockTimeout && SqlProviderDetection.IsNpgsql(connection)) {
                // The requested timeout must bound the nested scope's lock waits too (a nested [Idempotent] command
                // must not block unbounded on the claim row while holding the outer scope's locks). SET LOCAL lasts
                // to the end of the PHYSICAL transaction, so capture the ambient value first: the commit path
                // restores it when this nested scope exits. (Rolling back to the savepoint reverts it by itself.)
                restoreLockTimeout = await ReadLockTimeoutAsync(connection, ambient, ct).ConfigureAwait(false);
                await ApplyLockTimeoutAsync(connection, ambient, nestedLockTimeout, ct).ConfigureAwait(false);
            }

            // The nested unit of work takes on the role of the code that begins it (a handler of another module, called
            // through its contract), and puts the outer role back when it commits; rolling back to the savepoint takes the
            // switch back by itself.
            var outerRole = _transactionRole;
            if (roles is not null) await ApplyRoleAsync(connection, ct).ConfigureAwait(false);
            if (tenantRows is not null) await ApplyTenantAsync(connection, ct).ConfigureAwait(false);

            return new NestedScope(this, connection, ambient, savepoint, restoreLockTimeout, outerRole);
        }

        var transaction = options.IsolationLevel is { } isolationLevel
            ? await connection.BeginTransactionAsync(isolationLevel, ct).ConfigureAwait(false)
            : await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        CurrentTransaction = transaction;
        // The transaction starts under the role in force on the connection.
        _transactionRole = _sessionRole;
        // Microsoft.Data.Sqlite begins a transaction at ReadUncommitted deferred, and reports it as Serializable: it
        // holds no write lock until its first write, so a lock on the session must not rely on it (ADR-0151).
        DeferredSqliteTransaction =
            options.IsolationLevel == IsolationLevel.ReadUncommitted && SqlProviderDetection.IsSqlite(connection)
                ? transaction
                : null;

        try {
            if (_participants is { } participants)
                foreach (var participant in participants)
                    participant.Join(transaction);

            if (options.LockTimeout is { } lockTimeout && SqlProviderDetection.IsNpgsql(connection))
                await ApplyLockTimeoutAsync(connection, transaction, lockTimeout, ct).ConfigureAwait(false);

            if (roles is not null) await ApplyRoleAsync(connection, ct).ConfigureAwait(false);
            if (tenantRows is not null) await ApplyTenantAsync(connection, ct).ConfigureAwait(false);
        }
        catch {
            await EndAsync(transaction, false, CancellationToken.None).ConfigureAwait(false);
            await transaction.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        return new RootScope(this, transaction);
    }

    /// <inheritdoc />
    /// <remarks>
    /// The session holds no state of its own beyond the transaction, which has rolled back; each participant discards
    /// what it holds (ADR-0147).
    /// </remarks>
    public async ValueTask ResetAsync(CancellationToken ct) {
        if (_participants is not { } participants) return;

        foreach (var participant in participants) await participant.ResetAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// The locks of the exclusive stage (ADR-0156), with the checks and the statement of
    /// <see cref="SqlSessionLockExtensions.AdvisoryLockAsync"/>: <c>pg_advisory_xact_lock</c> per key on PostgreSQL,
    /// nothing on SQLite, whose write transaction holds the database. A <paramref name="lockTimeout"/> bounds these waits
    /// only: the transaction's own <c>lock_timeout</c> is read first and set back afterwards. A wait that fails aborts
    /// the transaction, so nothing is set back then.
    /// </remarks>
    async ValueTask IUnitOfWork.AdvisoryLockAsync(IReadOnlyList<string> keys, TimeSpan? lockTimeout, CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(keys);
        if (SqlSessionLocking.EnsureLockable(this) != SqlLockDialect.PostgreSql) return;

        var connection = await GetConnectionAsync(ct).ConfigureAwait(false);
        var transaction = CurrentTransaction!;
        string? restoreLockTimeout = null;
        if (lockTimeout is { } timeout) {
            restoreLockTimeout = await ReadLockTimeoutAsync(connection, transaction, ct).ConfigureAwait(false);
            await ApplyLockTimeoutAsync(connection, transaction, timeout, ct).ConfigureAwait(false);
        }

        foreach (var key in keys) await SqlSessionLockExtensions.LockAsync(this, key, ct).ConfigureAwait(false);

        if (restoreLockTimeout is not null)
            await RestoreLockTimeoutAsync(connection, transaction, restoreLockTimeout, ct).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync() {
        // A transaction still open when the scope ends dies with it (disposing it rolls back); the participants are
        // scoped too and are already gone.
        if (CurrentTransaction is { } transaction) {
            CurrentTransaction = null;
            await transaction.DisposeAsync().ConfigureAwait(false);
        }

        if (_connection is null) return;

        // A role set outside a transaction stays on the connection: reset it before the connection goes back to the pool,
        // so the next scope that borrows it starts as the login. A broken connection is discarded by the pool anyway.
        if (_sessionRole is not null) {
            await SqlSessionRoleStatements.ResetBeforeReturnAsync(_connection).ConfigureAwait(false);
            _sessionRole = null;
        }

        // The same for the tenant setting: the next scope on the connection starts with none. Unknown counts as set: a
        // transaction disposed above may have taken it back to a value set before it.
        if (tenantRows is not null && _tenantSetting != "") {
            await SqlTenantRowsSetting.ResetBeforeReturnAsync(_connection).ConfigureAwait(false);
            _tenantSetting = null;
        }

        await _connection.DisposeAsync().ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask FlushAsync(CancellationToken cancellationToken = default) {
        if (_participants is not { } participants) return;

        foreach (var participant in participants)
            await participant.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask NotifySavepointAsync(SqlSavepointAction action, string name, CancellationToken ct) {
        if (_participants is not { } participants) return;

        foreach (var participant in participants)
            await participant.SavepointAsync(action, name, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Detaches the ended transaction and tells every participant, each even when an earlier one fails, so none keeps
    /// a dead transaction. The first failure is rethrown afterwards.
    /// </summary>
    private async ValueTask EndAsync(DbTransaction transaction, bool committed, CancellationToken ct) {
        if (!ReferenceEquals(CurrentTransaction, transaction)) return;

        CurrentTransaction = null;
        // SET LOCAL ends with the transaction: the role set on the connection outside it is in force again.
        _transactionRole = _sessionRole;
        _savepointRoles?.Clear();
        // A rollback takes back a set_config made inside the transaction: set the tenant again before the next statement.
        if (!committed) _tenantSetting = null;
        if (_participants is not { } participants) return;

        Exception? failure = null;
        foreach (var participant in participants)
            try {
                await participant.LeaveAsync(committed, ct).ConfigureAwait(false);
            }
            catch (Exception ex) {
                failure ??= ex;
            }

        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
    }

    private static async Task ApplyLockTimeoutAsync(
        DbConnection connection, DbTransaction transaction, TimeSpan lockTimeout, CancellationToken ct) {
        // lock_timeout takes a value in milliseconds when no unit is given. SET LOCAL scopes it to the current
        // transaction. The value is a bounded integer we compute, not user input, so it is safe to inline.
        var milliseconds = (int)Math.Max(0, Math.Round(lockTimeout.TotalMilliseconds));
        var command = connection.CreateCommand();
        await using (command.ConfigureAwait(false)) {
            command.Transaction = transaction;
            command.CommandText = "SET LOCAL lock_timeout = " + milliseconds.ToString(CultureInfo.InvariantCulture);
            await command.RunNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    private static async Task<string> ReadLockTimeoutAsync(
        DbConnection connection, DbTransaction transaction, CancellationToken ct) {
        var command = connection.CreateCommand();
        await using (command.ConfigureAwait(false)) {
            command.Transaction = transaction;
            command.CommandText = "SELECT current_setting('lock_timeout')";
            var value = await command.RunScalarAsync(ct).ConfigureAwait(false);
            return value as string ?? "0";
        }
    }

    private static async Task RestoreLockTimeoutAsync(
        DbConnection connection, DbTransaction transaction, string value, CancellationToken ct) {
        // set_config(..., is_local: true) reverts at the end of the transaction like SET LOCAL, but takes the value
        // as a bound parameter (the captured ambient string), so it is injection-safe.
        var command = connection.CreateCommand();
        await using (command.ConfigureAwait(false)) {
            command.Transaction = transaction;
            command.CommandText = "SELECT set_config('lock_timeout', @value, true)";
            var parameter = command.CreateParameter();
            parameter.ParameterName = "value";
            parameter.Value = value;
            command.Parameters.Add(parameter);
            await command.RunNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The root scope that owns the physical transaction. Commit flushes the participants and commits; dispose
    /// without an explicit commit rolls back. Either way the session drops the transaction, so the next unit of work
    /// on the scope starts a fresh one.
    /// </summary>
    private sealed class RootScope(SqlSession session, DbTransaction transaction) : IUnitOfWorkScope {
        private bool _completed;

        public bool OwnsTransaction => true;

        public async ValueTask CommitAsync(CancellationToken ct) {
            await session.FlushAsync(ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
            _completed = true;
            await session.EndAsync(transaction, true, ct).ConfigureAwait(false);
        }

        public async ValueTask RollbackAsync(CancellationToken ct) {
            await transaction.RollbackAsync(ct).ConfigureAwait(false);
            _completed = true;
            await session.EndAsync(transaction, false, ct).ConfigureAwait(false);
        }

        public async ValueTask CreateSavepointAsync(string name, CancellationToken ct) {
            await transaction.SaveAsync(name, ct).ConfigureAwait(false);
            session.RememberSavepointRole(name);
            await session.NotifySavepointAsync(SqlSavepointAction.Created, name, ct).ConfigureAwait(false);
        }

        public async ValueTask RollbackToSavepointAsync(string name, CancellationToken ct) {
            await transaction.RollbackAsync(name, ct).ConfigureAwait(false);
            session.RestoreSavepointRole(name);
            await session.NotifySavepointAsync(SqlSavepointAction.RolledBackTo, name, ct).ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync() {
            // Disposing an uncommitted transaction rolls it back (the "dispose == rollback" contract). The session
            // drops it either way; a failed commit also lands here, still attached.
            try {
                await transaction.DisposeAsync().ConfigureAwait(false);
            }
            finally {
                if (!_completed) await session.EndAsync(transaction, false, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// A nested scope that joins the ambient transaction via a savepoint. It never commits or rolls back the physical
    /// transaction (the outer root scope owns that): commit flushes the participants and releases the savepoint,
    /// rollback discards only this nested handler's writes by rolling back to the savepoint. When the nested scope
    /// applied its own <c>lock_timeout</c> or took on another role, the commit path restores the captured ambient values
    /// (SET LOCAL would otherwise persist to the end of the physical transaction); rolling back to the savepoint reverts
    /// them by itself.
    /// </summary>
    private sealed class NestedScope(
        SqlSession session,
        DbConnection connection,
        DbTransaction transaction,
        string savepoint,
        string? restoreLockTimeout,
        string? outerRole) : IUnitOfWorkScope {
        private bool _completed;

        public async ValueTask CommitAsync(CancellationToken ct) {
            await session.FlushAsync(ct).ConfigureAwait(false);
            await transaction.ReleaseAsync(savepoint, ct).ConfigureAwait(false);
            _completed = true;
            await session.NotifySavepointAsync(SqlSavepointAction.Released, savepoint, ct).ConfigureAwait(false);
            if (restoreLockTimeout is not null)
                // Releasing the savepoint keeps this scope's SET LOCAL alive for the rest of the physical
                // transaction: put the ambient value back so the outer scope's statements are unaffected.
                await RestoreLockTimeoutAsync(connection, transaction, restoreLockTimeout, ct).ConfigureAwait(false);
            // The same for the role: the caller's statements after the call run as the caller's module again.
            await session.RestoreTransactionRoleAsync(connection, outerRole, ct).ConfigureAwait(false);
        }

        public async ValueTask RollbackAsync(CancellationToken ct) {
            await transaction.RollbackAsync(savepoint, ct).ConfigureAwait(false);
            _completed = true;
            session._transactionRole = outerRole;
            session._tenantSetting = null;
            await session.NotifySavepointAsync(SqlSavepointAction.RolledBackTo, savepoint, ct).ConfigureAwait(false);
        }

        public async ValueTask CreateSavepointAsync(string name, CancellationToken ct) {
            await transaction.SaveAsync(name, ct).ConfigureAwait(false);
            session.RememberSavepointRole(name);
            await session.NotifySavepointAsync(SqlSavepointAction.Created, name, ct).ConfigureAwait(false);
        }

        public async ValueTask RollbackToSavepointAsync(string name, CancellationToken ct) {
            await transaction.RollbackAsync(name, ct).ConfigureAwait(false);
            session.RestoreSavepointRole(name);
            await session.NotifySavepointAsync(SqlSavepointAction.RolledBackTo, name, ct).ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync() {
            if (_completed) return;

            // Dispose without an explicit commit rolls back this nested unit of work only, never the ambient
            // transaction the outer scope still owns.
            _completed = true;
            await transaction.RollbackAsync(savepoint, CancellationToken.None).ConfigureAwait(false);
            session._transactionRole = outerRole;
            session._tenantSetting = null;
            await session.NotifySavepointAsync(SqlSavepointAction.RolledBackTo, savepoint, CancellationToken.None)
                .ConfigureAwait(false);
        }
    }

    private void RememberSavepointRole(string name) {
        if (roles is not null) (_savepointRoles ??= new Dictionary<string, string?>(StringComparer.Ordinal))[name] = _transactionRole;
    }

    // Rolling back to a savepoint takes back every SET LOCAL made after it.
    private void RestoreSavepointRole(string name) {
        _tenantSetting = null;
        if (_savepointRoles is not null && _savepointRoles.TryGetValue(name, out var role)) _transactionRole = role;
    }
}
