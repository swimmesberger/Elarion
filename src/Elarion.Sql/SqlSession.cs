using System.Data;
using System.Data.Common;
using System.Globalization;
using Elarion.Abstractions.Coordination;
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
/// The same class is the scope's <see cref="ISqlOwnStoreSession"/>: on a host with one database the catalog is that
/// database and the session is one instance; on a store per tenant the catalog's session is a second instance over the
/// catalog's database, which no decorator drives, so its statements commit on their own (ADR-0160).
/// </para>
/// <para>
/// The session asks the <see cref="ISqlDatabase"/> for its data source again on every use and refuses a different one:
/// a database that routes per scope (the tenant in scope) is then asked each time, and a scope that changed its tenant
/// after its first statement fails instead of running on the first tenant's store.
/// </para>
/// <para>
/// With <see cref="SqlTenantRowsSetting"/> (a PostgreSQL host that enforces tenant rows, ADR-0190) the session sets
/// <c>elarion.tenant</c> to the tenant of <paramref name="tenant"/> the same way: with <c>set_config</c> when it differs
/// from the value it last set on the connection, again after a rollback took that back, and empty before the connection
/// goes back to the pool. A connection that a pooler shares between clients is refused with the first value (ADR-0321).
/// </para>
/// <para>
/// The hints of the scope's <see cref="ICommitHints"/> are handed over after every participant has written and right before the
/// commit, so nothing but the commit follows them (ADR-0300).
/// </para>
/// </remarks>
internal sealed class SqlSession(
    ISqlDatabase database,
    ITenantContext? tenant = null,
    SqlTenantRowsSetting? tenantRows = null,
    INodeHints? hints = null)
    : ISqlSession, ISqlOwnStoreSession, ISqlSessionEnlistment, IUnitOfWork {
    private DbConnection? _connection;
    private DbDataSource? _dataSource;
    private List<ISqlSessionParticipant>? _participants;
    private SqlCommitHints? _commitHints;

    // The value of elarion.tenant this session last set on the connection, or null when it is not known: never set, or
    // taken back by a rollback or the connection's return to the pool. Only tracked with tenantRows.
    private string? _tenantSetting;

    // Monotonic per-scope counter so nested savepoint names never collide when a command chain nests more than one
    // level deep.
    private int _nestingDepth;

    // The statement that sets the lock timeout of the open transaction, while it still has to be sent: it goes with the first
    // statement of the transaction (ConnectionToRunAsync). Null once it was sent, and without a timeout.
    private string? _setLockTimeout;

    // Whether somebody besides the tier was given the connection. They may keep it and run a statement on it without asking
    // again, so from then on a transaction sets its lock timeout when it begins.
    private bool _connectionIsShared;

    // The units of work that are open and began in a scope without a database (ISqlDatabase.HasDataSource).
    private int _unitsWithoutDatabase;

    /// <inheritdoc />
    public DbTransaction? CurrentTransaction { get; private set; }

    /// <summary>The hints that go with this session's commits: the scope's <see cref="ICommitHints"/>.</summary>
    internal ICommitHints CommitHints => _commitHints ??= new SqlCommitHints(this, hints ?? throw new InvalidOperationException(
        "Nothing carries hints (INodeHints). The composition of a host registers it; without one, call AddElarionNodeHints()."));

    /// <inheritdoc />
    public ITenantContext? TenantContext => tenant;

    /// <inheritdoc />
    public ISqlBatchDriver? BatchDriver => database.BatchDriver;

    /// <summary>The SQLite transaction this session began deferred, without the write lock; see <see cref="BeginAsync"/>.</summary>
    internal DbTransaction? DeferredSqliteTransaction { get; private set; }

    /// <inheritdoc />
    /// <remarks>A real database transaction: rolling back (or back to a savepoint) discards the scope's writes.</remarks>
    public bool SupportsRollback => true;

    /// <inheritdoc />
    public bool IsOpen => CurrentTransaction is not null;

    /// <inheritdoc />
    public bool HasPendingChanges => PendingChanges() is not null;

    /// <inheritdoc />
    /// <remarks>
    /// Read for the first time in a transaction that has not sent anything, it sends the transaction's lock timeout, on the
    /// calling thread: whoever has the connection may use it at once.
    /// </remarks>
    public DbConnection Connection {
        get {
            var connection = ScopeConnection;
            _connectionIsShared = true;
            SetLockTimeout();
            return connection;
        }
    }

    private DbConnection ScopeConnection {
        get {
            var dataSource = database.GetDataSource();
            // The unit of work has no transaction this statement could be part of, and its handler would take it for one.
            if (_unitsWithoutDatabase > 0)
                throw new InvalidOperationException(
                    "The unit of work began in no tenant or in the system scope, where the scope has no database, and the "
                    + "scope entered a tenant since: a statement in that tenant's store would not be part of the unit of "
                    + "work. Enter the tenant before the command is sent, or do the tenant's work in a scope of its own "
                    + "(ITenantLoop does).");

            if (_connection is null) {
                _dataSource = dataSource;
                _connection = dataSource.CreateConnection();
                // A closed connection goes back to the pool, whose reset ends the tenant setting made on it: whoever
                // closed it (a participant that opened it itself), the next open starts without one.
                if (tenantRows is not null) _connection.StateChange += OnStateChange;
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
    public ValueTask<DbConnection> GetConnectionAsync(CancellationToken cancellationToken = default) {
        _connectionIsShared = true;
        return SettledConnectionAsync(cancellationToken);
    }

    /// <summary>
    /// The connection for a command that runs through <see cref="SqlSessionExecution"/>. When the open transaction still has to
    /// set its lock timeout, that command takes the statement with it, and a transaction waits for the server once less.
    /// </summary>
    internal async ValueTask<DbConnection> ConnectionToRunAsync(CancellationToken cancellationToken) {
        var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        if (tenantRows is not null) await ApplyTenantAsync(tenantRows, connection, cancellationToken).ConfigureAwait(false);
        return connection;
    }

    /// <summary>The connection for any other command of the tier: the open transaction has its lock timeout.</summary>
    internal async ValueTask<DbConnection> SettledConnectionAsync(CancellationToken cancellationToken) {
        var connection = await ConnectionToRunAsync(cancellationToken).ConfigureAwait(false);
        await SetLockTimeoutAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }

    /// <summary>Whether the open transaction still has to set its lock timeout.</summary>
    internal bool HasLockTimeoutToSet => _setLockTimeout is not null;

    /// <summary>
    /// Runs <paramref name="command"/>, the first of the transaction, behind the statement that sets the lock timeout: as a batch
    /// of the two, or as one text where the command holds several statements: Npgsql takes those apart when the parameters have
    /// names, or there are none, and never in a batch.
    /// </summary>
    internal async Task<T> RunFirstAsync<T>(DbCommand command, Func<DbCommand, CancellationToken, Task<T>> run,
        Func<DbBatch, CancellationToken, Task<T>> runBatch, CancellationToken cancellationToken) {
        var parameters = command.Parameters;
        var severalStatements = command.CommandText.Contains(';')
                                && (parameters.Count == 0 || parameters[0].ParameterName.Length > 0);
        // Without a parameter the host can have switched that off (Npgsql.EnableSqlRewriting), and the text still be good.
        if (severalStatements && parameters.Count == 0) {
            await SetLockTimeoutAsync(cancellationToken).ConfigureAwait(false);
            return await run(command, cancellationToken).ConfigureAwait(false);
        }

        try {
            T answer;
            if (severalStatements) {
                command.CommandText = _setLockTimeout + "; " + command.CommandText;
                answer = await run(command, cancellationToken).ConfigureAwait(false);
            }
            else {
                // Not disposed: a reader reads from it, and it holds nothing of its own.
                var batch = ScopeConnection.CreateBatch();
                batch.Transaction = CurrentTransaction;
                batch.Timeout = command.CommandTimeout;
                AddLockTimeout(batch);
                ISqlBatchStatement.Move(command, batch);
                answer = await runBatch(batch, cancellationToken).ConfigureAwait(false);
            }

            LockTimeoutWasSet();
            return answer;
        }
        catch (Exception exception) when (SqlBatch.IsAStatementsFailure(exception)) {
            // The statement failed, behind the timeout. Any other error, as a value the driver cannot write, may have come before
            // anything was sent: then the next statement takes the timeout along.
            LockTimeoutWasSet();
            throw;
        }
    }

    /// <summary>
    /// Puts the statement that sets the lock timeout in front of a batch that is the first of the transaction. Its caller says with
    /// <see cref="LockTimeoutWasSet"/> that the batch ran.
    /// </summary>
    internal void AddLockTimeout(DbBatch batch) {
        if (_setLockTimeout is not { } statement) return;

        var command = batch.CreateBatchCommand();
        command.CommandText = statement;
        batch.BatchCommands.Add(command);
    }

    /// <summary>The server has the statement of <see cref="AddLockTimeout"/>.</summary>
    internal void LockTimeoutWasSet() {
        _setLockTimeout = null;
    }

    /// <summary>Sets the lock timeout of the open transaction, when that is still to be done, in a round trip of its own.</summary>
    internal async ValueTask SetLockTimeoutAsync(CancellationToken cancellationToken) {
        if (_setLockTimeout is not { } statement) return;

        var command = CreateLockTimeoutCommand(statement);
        await using (command.ConfigureAwait(false)) {
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        _setLockTimeout = null;
    }

    private void SetLockTimeout() {
        if (_setLockTimeout is not { } statement) return;

        using var command = CreateLockTimeoutCommand(statement);
        command.ExecuteNonQuery();
        _setLockTimeout = null;
    }

    private DbCommand CreateLockTimeoutCommand(string statement) {
        var command = ScopeConnection.CreateCommand();
        command.Transaction = CurrentTransaction;
        command.CommandText = statement;
        return command;
    }

    /// <inheritdoc />
    public async ValueTask PrepareStatementAsync(CancellationToken cancellationToken = default) {
        if (_connection is not { State: ConnectionState.Open } connection) return;

        if (tenantRows is not null) await ApplyTenantAsync(tenantRows, connection, cancellationToken).ConfigureAwait(false);
        await SetLockTimeoutAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void PrepareStatement() {
        if (_connection is not { State: ConnectionState.Open } connection) return;

        SetLockTimeout();
        if (tenantRows is not null) {
            var value = TenantValue();
            if (!string.Equals(value, _tenantSetting, StringComparison.Ordinal)) {
                tenantRows.Apply(connection, CurrentTransaction, value);
                _tenantSetting = value;
            }
        }
    }

    /// <inheritdoc />
    public void ReleaseConnection() {
        if (CurrentTransaction is not null || _connection is not { State: ConnectionState.Open } connection) return;

        if (tenantRows is not null && !string.IsNullOrEmpty(_tenantSetting)) {
            tenantRows.Apply(connection, null, "");
            _tenantSetting = "";
        }
    }

    // The value elarion.tenant takes for the code that runs now: '*' in the system scope, the tenant, else empty.
    private string TenantValue() {
        return SqlTenantRowsSetting.ValueOf(tenant);
    }

    // Sets elarion.tenant on the connection when the value differs from the one this session set last.
    private async ValueTask ApplyTenantAsync(SqlTenantRowsSetting setting, DbConnection connection,
        CancellationToken cancellationToken) {
        var value = TenantValue();
        if (string.Equals(value, _tenantSetting, StringComparison.Ordinal)) return;

        await setting.ApplyAsync(connection, this, value, cancellationToken).ConfigureAwait(false);
        _tenantSetting = value;
    }

    private async ValueTask<DbConnection> OpenAsync(CancellationToken cancellationToken) {
        // One connection object for the scope. It is opened here when it is not open: a participant that opened it
        // itself outside a transaction may have closed it again, which returns it to the pool and is harmless.
        var connection = ScopeConnection;
        if (connection.State == ConnectionState.Open) return connection;

        if (connection.State == ConnectionState.Broken) await connection.CloseAsync().ConfigureAwait(false);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }

    private void OnStateChange(object sender, StateChangeEventArgs e) {
        if (e.CurrentState is not (ConnectionState.Closed or ConnectionState.Broken)) return;

        _tenantSetting = null;
    }

    /// <inheritdoc />
    public void Enlist(ISqlSessionParticipant participant) {
        ArgumentNullException.ThrowIfNull(participant);

        (_participants ??= []).Add(participant);
        if (CurrentTransaction is { } transaction) participant.Join(transaction);
    }

    /// <inheritdoc />
    /// <remarks>
    /// In a scope without a database (<see cref="ISqlDatabase.HasDataSource"/>) the unit of work holds no transaction
    /// (ADR-0160): a command that works on the catalog runs, whose statements commit on their own, and a statement on this
    /// session is refused as it is without a unit of work.
    /// </remarks>
    public async ValueTask<IUnitOfWorkScope> BeginAsync(UnitOfWorkOptions options, CancellationToken ct) {
        if (!database.HasDataSource) {
            ct.ThrowIfCancellationRequested();
            _unitsWithoutDatabase++;
            return new ScopeWithoutDatabase(this);
        }

        var connection = await OpenAsync(ct).ConfigureAwait(false);

        if (CurrentTransaction is { } ambient) {
            // The level of a running transaction cannot change: refuse a different one instead of running weaker
            // (or stronger) than the joining handler declared (ADR-0123).
            if (options.IsolationLevel is { } requested && requested != ambient.IsolationLevel)
                throw new InvalidOperationException(
                    $"A unit of work asked for isolation level {requested}, but it joins an open transaction at " +
                    $"{ambient.IsolationLevel}. Declare the level on the outermost handler.");

            // Before the savepoint: rolling back to it would take the timeout of the whole transaction back.
            await SetLockTimeoutAsync(ct).ConfigureAwait(false);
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
                restoreLockTimeout = await ExchangeLockTimeoutAsync(connection, ambient, nestedLockTimeout, ct).ConfigureAwait(false);
            }

            if (tenantRows is not null) await ApplyTenantAsync(tenantRows, connection, ct).ConfigureAwait(false);

            return new NestedScope(this, connection, ambient, savepoint, restoreLockTimeout);
        }

        var transaction = options.IsolationLevel is { } isolationLevel
            ? await connection.BeginTransactionAsync(isolationLevel, ct).ConfigureAwait(false)
            : await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        CurrentTransaction = transaction;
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

            if (options.LockTimeout is { } lockTimeout && SqlProviderDetection.IsNpgsql(connection)) {
                // SET LOCAL scopes it to the transaction. The value is a number computed here, not input, so it is safe to inline.
                _setLockTimeout = "SET LOCAL lock_timeout = " + Milliseconds(lockTimeout);
                if (_connectionIsShared) await SetLockTimeoutAsync(ct).ConfigureAwait(false);
            }

            if (tenantRows is not null) await ApplyTenantAsync(tenantRows, connection, ct).ConfigureAwait(false);
        }
        catch {
            await EndAsync(transaction, false, CancellationToken.None).ConfigureAwait(false);
            await transaction.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        return new RootScope(this, transaction);
    }

    /// <summary>The first unwritten work a participant holds, by name; <see langword="null"/> when none does.</summary>
    internal string? PendingChanges() {
        return _participants?.Select(static participant => participant.PendingChanges)
            .FirstOrDefault(static pending => pending is not null);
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

        if (lockTimeout is not { } timeout) {
            foreach (var key in keys) await SqlSessionLockExtensions.LockAsync(this, key, ct).ConfigureAwait(false);
            return;
        }

        var connection = await SettledConnectionAsync(ct).ConfigureAwait(false);
        var transaction = CurrentTransaction!;
        var restoreLockTimeout = await ExchangeLockTimeoutAsync(connection, transaction, timeout, ct).ConfigureAwait(false);
        foreach (var key in keys) await SqlSessionLockExtensions.LockAsync(this, key, ct).ConfigureAwait(false);
        await RestoreLockTimeoutAsync(connection, transaction, restoreLockTimeout, ct).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync() {
        // A transaction still open when the scope ends dies with it (disposing it rolls back); the participants are
        // scoped too and are already gone.
        if (CurrentTransaction is { } transaction) {
            CurrentTransaction = null;
            _setLockTimeout = null;
            await transaction.DisposeAsync().ConfigureAwait(false);
        }

        if (_connection is null) return;

        // A tenant setting made outside a transaction stays on the connection: clear it before the connection goes back to
        // the pool, so the next scope on the connection starts with none. Unknown counts as set: a transaction disposed
        // above may have taken it back to a value set before it. A broken connection is discarded by the pool anyway.
        if (tenantRows is not null && _tenantSetting != "") {
            await tenantRows.ResetBeforeReturnAsync(_connection).ConfigureAwait(false);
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
        _commitHints?.Savepoint(action, name);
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
        // Not sent: the transaction ran no statement that could have waited.
        _setLockTimeout = null;
        // A rollback takes back a set_config made inside the transaction: set the tenant again before the next statement.
        if (!committed) {
            _tenantSetting = null;
            _commitHints?.Clear();
        }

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

    // lock_timeout takes a value in milliseconds when no unit is given.
    private static string Milliseconds(TimeSpan lockTimeout) {
        return ((int)Math.Max(0, Math.Round(lockTimeout.TotalMilliseconds))).ToString(CultureInfo.InvariantCulture);
    }

    // Sets the timeout for the rest of the transaction, as SET LOCAL does, and answers the one that held until then. The value is
    // read before it is set: OFFSET 0 keeps the inner query one of its own.
    private static async Task<string> ExchangeLockTimeoutAsync(
        DbConnection connection, DbTransaction transaction, TimeSpan lockTimeout, CancellationToken ct) {
        var command = connection.CreateCommand();
        await using (command.ConfigureAwait(false)) {
            command.Transaction = transaction;
            command.CommandText = "SELECT held.value, set_config('lock_timeout', '" + Milliseconds(lockTimeout)
                                  + "', true) FROM (SELECT current_setting('lock_timeout') AS value OFFSET 0) held";
            return await command.RunScalarAsync(ct).ConfigureAwait(false) as string ?? "0";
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
            var hints = session._commitHints is { } waiting
                ? await waiting.PrepareAsync(transaction, session._dataSource, ct).ConfigureAwait(false)
                : null;
            try {
                await transaction.CommitAsync(ct).ConfigureAwait(false);
            }
            catch (Exception failure) {
                hints?.Ended(!IsRefused(failure));
                throw;
            }

            _completed = true;
            hints?.Ended(true);
            await session.EndAsync(transaction, true, ct).ConfigureAwait(false);
            if (hints is not null) await hints.HeardAsync().ConfigureAwait(false);
        }

        // The server said that it did not commit: a constraint checked at the end, a conflict, a lock it did not get. After
        // anything else, such as a broken connection, nobody knows. SQLite is in the process: a COMMIT that fails has not happened.
        private static bool IsRefused(Exception failure) {
            return failure is DbException { SqlState: ['2', '3', ..] or ['4', '0', ..] or ['5', '5', ..] }
                || SqlProviderDetection.IsSqlite(failure);
        }

        public async ValueTask RollbackAsync(CancellationToken ct) {
            await transaction.RollbackAsync(ct).ConfigureAwait(false);
            _completed = true;
            await session.EndAsync(transaction, false, ct).ConfigureAwait(false);
        }

        public async ValueTask CreateSavepointAsync(string name, CancellationToken ct) {
            await session.SetLockTimeoutAsync(ct).ConfigureAwait(false);
            await transaction.SaveAsync(name, ct).ConfigureAwait(false);
            await session.NotifySavepointAsync(SqlSavepointAction.Created, name, ct).ConfigureAwait(false);
        }

        public async ValueTask RollbackToSavepointAsync(string name, CancellationToken ct) {
            await transaction.RollbackAsync(name, ct).ConfigureAwait(false);
            session.RolledBackToSavepoint();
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
    /// The unit of work of a scope that has no database: there is no transaction, so nothing to commit, to roll back or to
    /// run again. Until it is disposed the session refuses every statement, also after the scope entered a tenant.
    /// </summary>
    private sealed class ScopeWithoutDatabase(SqlSession session) : IUnitOfWorkScope {
        private bool _disposed;

        public bool OwnsTransaction => false;

        public bool RollsBack => false;

        // A participant that holds back a write must not lose it silently: its flush asks for the database and is refused.
        public ValueTask CommitAsync(CancellationToken ct) {
            return session.FlushAsync(ct);
        }

        public ValueTask RollbackAsync(CancellationToken ct) {
            return ValueTask.CompletedTask;
        }

        public ValueTask CreateSavepointAsync(string name, CancellationToken ct) {
            return ValueTask.CompletedTask;
        }

        public ValueTask RollbackToSavepointAsync(string name, CancellationToken ct) {
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync() {
            if (_disposed) return ValueTask.CompletedTask;

            _disposed = true;
            session._unitsWithoutDatabase--;
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>
    /// A nested scope that joins the ambient transaction via a savepoint. It never commits or rolls back the physical
    /// transaction (the outer root scope owns that): commit flushes the participants and releases the savepoint,
    /// rollback discards only this nested handler's writes by rolling back to the savepoint. When the nested scope
    /// applied its own <c>lock_timeout</c>, the commit path restores the captured ambient value (SET LOCAL would otherwise
    /// persist to the end of the physical transaction); rolling back to the savepoint reverts it by itself.
    /// </summary>
    private sealed class NestedScope(
        SqlSession session,
        DbConnection connection,
        DbTransaction transaction,
        string savepoint,
        string? restoreLockTimeout) : IUnitOfWorkScope {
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
        }

        public async ValueTask RollbackAsync(CancellationToken ct) {
            await transaction.RollbackAsync(savepoint, ct).ConfigureAwait(false);
            _completed = true;
            session._tenantSetting = null;
            await session.NotifySavepointAsync(SqlSavepointAction.RolledBackTo, savepoint, ct).ConfigureAwait(false);
        }

        public async ValueTask CreateSavepointAsync(string name, CancellationToken ct) {
            await transaction.SaveAsync(name, ct).ConfigureAwait(false);
            await session.NotifySavepointAsync(SqlSavepointAction.Created, name, ct).ConfigureAwait(false);
        }

        public async ValueTask RollbackToSavepointAsync(string name, CancellationToken ct) {
            await transaction.RollbackAsync(name, ct).ConfigureAwait(false);
            session.RolledBackToSavepoint();
            await session.NotifySavepointAsync(SqlSavepointAction.RolledBackTo, name, ct).ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync() {
            if (_completed) return;

            // Dispose without an explicit commit rolls back this nested unit of work only, never the ambient
            // transaction the outer scope still owns.
            _completed = true;
            await transaction.RollbackAsync(savepoint, CancellationToken.None).ConfigureAwait(false);
            session._tenantSetting = null;
            await session.NotifySavepointAsync(SqlSavepointAction.RolledBackTo, savepoint, CancellationToken.None)
                .ConfigureAwait(false);
        }
    }

    // Rolling back to a savepoint takes back every set_config made after it.
    private void RolledBackToSavepoint() {
        _tenantSetting = null;
    }
}
