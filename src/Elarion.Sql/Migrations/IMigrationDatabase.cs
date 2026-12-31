using System.Data.Common;

namespace Elarion.Migrations;

/// <summary>
/// The database-specific half of the migration engine (ADR-0060): opens locked, single-threaded sessions
/// for the neutral <see cref="MigrationRunner"/> to orchestrate. One provider per database engine
/// (<c>Elarion.Sql.PostgreSql</c>, <c>Elarion.Sql.Sqlite</c>); the runner supplies the plan, the ordering and
/// the roll-forward policy — transactions included — and the provider supplies the lock, the history-table SQL
/// and SQL execution.
/// </summary>
public interface IMigrationDatabase {
    /// <summary>
    /// Opens a dedicated connection for one migration operation. When <paramref name="exclusive"/> is
    /// <see langword="true"/> the session also acquires the engine's exclusive migration lock (waiting up
    /// to the options' lock timeout) so concurrent runners serialize; read-only operations
    /// (<see cref="IMigrationRunner.ValidateAsync"/>, <see cref="IMigrationRunner.GetPendingAsync"/>) pass
    /// <see langword="false"/>. Disposing the session releases the lock and closes the connection.
    /// </summary>
    Task<IMigrationSession> ConnectAsync(bool exclusive, CancellationToken cancellationToken);

    /// <summary>
    /// A run of <see cref="IMigrationRunner.MigrateAsync"/> succeeded, whether or not it applied a step, and its session is
    /// closed. A provider whose connections remember something of the database, such as its types, reads that again here for
    /// the connections the application uses: this run may have changed it, or the one it waited for (ADR-0319). The default
    /// does nothing.
    /// </summary>
    /// <param name="cancellationToken">Cancels the reading.</param>
    Task RefreshAsync(CancellationToken cancellationToken) {
        return Task.CompletedTask;
    }
}

/// <summary>
/// A single migration session over one dedicated connection: the history tables of the plan's streams plus SQL
/// execution. The runner owns transaction scope — it begins a transaction on <see cref="Connection"/> and passes it
/// to <see cref="IMigrationHistory.InsertAsync"/> and <see cref="ExecuteSqlAsync"/> — so a step's writes and its
/// history row commit or roll back together. All calls run sequentially on the one connection, never concurrently.
/// Disposal releases any exclusive lock the session holds and closes the connection.
/// </summary>
public interface IMigrationSession : IAsyncDisposable {
    /// <summary>The session's open connection, which holds the exclusive lock for an exclusive session.</summary>
    DbConnection Connection { get; }

    /// <summary>
    /// The history table at <paramref name="location"/>, on this session's connection (ADR-0143): the application's
    /// stream keeps it where the connection points, a module's stream in the module's schema. Creates nothing; see
    /// <see cref="IMigrationHistory.EnsureTableAsync"/>.
    /// </summary>
    /// <param name="location">Where the history lives; its names are plain identifiers the runner has checked.</param>
    IMigrationHistory GetHistory(MigrationHistoryLocation location);

    /// <summary>
    /// Executes <paramref name="sql"/>: as one command in <paramref name="transaction"/> when given, otherwise
    /// outside any transaction with the engine's autocommit rules (PostgreSQL runs the script statement by
    /// statement so <c>CREATE INDEX CONCURRENTLY</c> works). Provider exceptions propagate; the runner wraps
    /// them in <see cref="MigrationExecutionException"/>.
    /// </summary>
    Task ExecuteSqlAsync(string sql, DbTransaction? transaction, CancellationToken cancellationToken);

    /// <summary>
    /// Executes a baseline script (ADR-0139) in <paramref name="transaction"/>: the output of the database's own dump
    /// tool, run on a database whose history is empty. The runner has removed the dump tool's client lines; the
    /// provider adapts what else the tool writes for a restore into an empty database and not for a session that goes
    /// on, and leaves the session's settings as it found them, so the steps after the baseline script run as they
    /// would without it. The default runs the script like any other.
    /// </summary>
    Task ExecuteBaselineScriptAsync(string sql, DbTransaction transaction, CancellationToken cancellationToken) {
        return ExecuteSqlAsync(sql, transaction, cancellationToken);
    }

    /// <summary>
    /// A step is about to run (ADR-0264): a provider limits the wait for the locks its statements request here
    /// (<see cref="MigrationOptions.StepLockTimeout"/>), for the step's transaction, or for the session until
    /// <see cref="EndStepAsync"/> when the step has none. Called before every run of the step. The default does nothing.
    /// </summary>
    /// <param name="step">The step and its transaction.</param>
    /// <param name="cancellationToken">Cancels the preparation.</param>
    Task BeginStepAsync(MigrationSessionStep step, CancellationToken cancellationToken) {
        return Task.CompletedTask;
    }

    /// <summary>
    /// The step that <see cref="BeginStepAsync"/> began without a transaction ended, however it ended: a provider takes
    /// back what it set on the session. It does not throw, since the step's own failure matters more. Not called for a step
    /// with a transaction, whose end takes the settings with it. The default does nothing.
    /// </summary>
    Task EndStepAsync(MigrationSessionStep step) {
        return Task.CompletedTask;
    }

    /// <summary>
    /// Whether <paramref name="exception"/> says that a step did not get a lock in time or lost a deadlock (ADR-0264),
    /// and what is known of the step then. The runner runs a transactional step again after it; outside a transaction the
    /// session has already repeated what may be repeated. The default knows no such failure.
    /// </summary>
    /// <returns>The conflict, or <see langword="null"/> for every other failure.</returns>
    MigrationLockConflict? FindLockConflict(Exception exception) {
        return null;
    }

    /// <summary>
    /// Every history table named <paramref name="tableName"/> in the database, without writing anything: where the
    /// connection points as a location without a schema, the way the application's stream names its own, and every
    /// other one with the schema it is in (SQLite: a table <c>{schema}_{tableName}</c> gives that schema). The runner
    /// finds the orphaned streams among them. The default finds none.
    /// </summary>
    /// <param name="tableName">The history table name, a plain identifier the runner has checked.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    Task<IReadOnlyList<MigrationHistoryLocation>> FindHistoriesAsync(string tableName,
        CancellationToken cancellationToken) {
        return Task.FromResult<IReadOnlyList<MigrationHistoryLocation>>([]);
    }

    /// <summary>
    /// The ids in EF Core's own history table, <c>__EFMigrationsHistory</c>, where the connection points, without writing
    /// anything; empty when there is no such table (ADR-0330). The runner compares them with the ids a baseline script names,
    /// on a database whose migration history is empty. The default finds none, so such a database is treated as a new one.
    /// </summary>
    /// <param name="cancellationToken">Cancels the query.</param>
    Task<IReadOnlyList<string>> FindEntityFrameworkMigrationsAsync(CancellationToken cancellationToken) {
        return Task.FromResult<IReadOnlyList<string>>([]);
    }

    /// <summary>
    /// Drops the orphaned stream whose history is at <paramref name="history"/>, a location
    /// <see cref="FindHistoriesAsync"/> found with a schema: the schema with everything in it where the database has
    /// schemas, the history table alone where it has none. Called by an exclusive session only, once the runner has
    /// checked that no stream of the plan keeps its history there.
    /// </summary>
    /// <returns>Whether the stream's tables and data were dropped with its history.</returns>
    /// <exception cref="NotSupportedException">The provider does not drop migration streams.</exception>
    Task<bool> DropStreamAsync(MigrationHistoryLocation history, CancellationToken cancellationToken) {
        throw new NotSupportedException($"{GetType().Name} does not drop migration streams.");
    }

    /// <summary>
    /// The plan an operation drives, before it touches the first history (ADR-0172). A provider that gives each stream a
    /// database role of its own provisions them here in an exclusive session (creates the roles, grants them, hands each
    /// stream's schema to its role); a read-only session only keeps the plan. The default does nothing.
    /// </summary>
    /// <param name="plan">Every stream of the plan, and which of them this operation runs.</param>
    /// <param name="cancellationToken">Cancels the provisioning.</param>
    Task BeginPlanAsync(MigrationSessionPlan plan, CancellationToken cancellationToken) {
        return Task.CompletedTask;
    }

    /// <summary>
    /// The operation is about to work on <paramref name="stream"/> (<see langword="null"/> for the application's): every
    /// history call and every step until the next call is the stream's. A provider that gives each stream a database role
    /// switches to the stream's role here, so the objects its steps create belong to it. The default does nothing.
    /// </summary>
    Task EnterStreamAsync(string? stream, CancellationToken cancellationToken) {
        return Task.CompletedTask;
    }

    /// <summary>
    /// The steps of <paramref name="stream"/> ran, in an exclusive session: a provider that gives each stream a database
    /// role grants what the stream publishes (its read surface) to the other roles here, before a stream that reads it
    /// runs. The default does nothing.
    /// </summary>
    Task CompleteStreamAsync(string? stream, CancellationToken cancellationToken) {
        return Task.CompletedTask;
    }

    /// <summary>
    /// Every stream of a run completed, in an exclusive session: a provider that gives each stream a database role
    /// grants the application's shared objects to the module roles here, and goes back to the login's own role. The
    /// default does nothing.
    /// </summary>
    Task EndPlanAsync(CancellationToken cancellationToken) {
        return Task.CompletedTask;
    }
}

/// <summary>
/// The streams of the plan an operation drives, as the session learns them before it touches a history (ADR-0172):
/// every stream of the plan, of both sets on a store per tenant, in run order with the application's last.
/// </summary>
public sealed record MigrationSessionPlan {
    /// <summary>Every stream of the plan, in run order, the application's last.</summary>
    public required IReadOnlyList<MigrationSessionStream> Streams { get; init; }
}

/// <summary>One stream of a <see cref="MigrationSessionPlan"/>.</summary>
public sealed record MigrationSessionStream {
    /// <summary>The stream's name; <see langword="null"/> for the application's.</summary>
    public string? Name { get; init; }

    /// <summary>The schema the stream keeps its history in, a plain identifier; <see langword="null"/> where the connection points.</summary>
    public string? Schema { get; init; }

    /// <summary>The relations of its schema the stream's module publishes as its read surface, each <c>schema.name</c>.</summary>
    public IReadOnlyList<string> ReadSurface { get; init; } = [];

    /// <summary>The set of steps the stream belongs to.</summary>
    public MigrationStore Store { get; init; } = MigrationStore.Every;

    /// <summary>Whether this operation runs the stream on this database (its set is the runner's).</summary>
    public bool Runs { get; init; }
}

/// <summary>One run of a step, as the session learns of it (<see cref="IMigrationSession.BeginStepAsync"/>).</summary>
public sealed record MigrationSessionStep {
    /// <summary>The step and its stream, as a log line names them.</summary>
    public required string DisplayName { get; init; }

    /// <summary>The step's transaction, or <see langword="null"/> for a step that runs without one.</summary>
    public DbTransaction? Transaction { get; init; }
}

/// <summary>
/// A run of a step that ended because another session was in the way (<see cref="IMigrationSession.FindLockConflict"/>).
/// </summary>
public sealed record MigrationLockConflict {
    /// <summary>Whether the database ended a deadlock; otherwise a lock was not available in time.</summary>
    public bool IsDeadlock { get; init; }

    /// <summary>How many times the statement that ended ran; more than one only outside a transaction.</summary>
    public int Runs { get; init; } = 1;

    /// <summary>
    /// Outside a transaction, whether a statement of the step may have changed the database and stays: one before the
    /// statement that ended, or a part of that one. <see langword="true"/> when the session does not know.
    /// </summary>
    public bool LeavesChanges { get; init; } = true;
}

/// <summary>
/// Where one stream's history table lives (ADR-0143). The application's stream has no schema of its own and keeps
/// its history where the connection points; a module's stream names its schema.
/// </summary>
public sealed record MigrationHistoryLocation {
    /// <summary>
    /// The schema of the table, or <see langword="null"/> for where the connection points (PostgreSQL: the first
    /// schema of the connection's <c>Search Path</c>). A provider without schemas (SQLite) names the table
    /// <c>{schema}_{table}</c> instead.
    /// </summary>
    public string? Schema { get; init; }

    /// <summary>The table name.</summary>
    public required string TableName { get; init; }

    /// <summary>The location as logs and messages name it: <c>schema.table</c>, or the table alone.</summary>
    public override string ToString() {
        return Schema is null ? TableName : $"{Schema}.{TableName}";
    }
}

/// <summary>
/// One stream's history table on an <see cref="IMigrationSession"/>: the operations the
/// <see cref="MigrationRunner"/> drives. The row of a transactional step is inserted in that step's transaction.
/// </summary>
public interface IMigrationHistory {
    /// <summary>
    /// Creates the table and its version uniqueness constraint if they do not exist, first creating the location's
    /// schema when it names one that is missing, and upgrades a table written by the script-only runner
    /// (ADR-0057/0060) in place to the step-shaped layout. Called by exclusive sessions only.
    /// </summary>
    Task EnsureTableAsync(CancellationToken cancellationToken);

    /// <summary>Whether the table already exists (read-only sessions use this before loading).</summary>
    Task<bool> ExistsAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Loads every row in ascending <c>installed_rank</c> order. A table of the pre-step layout is read as
    /// step-shaped rows (kind <c>sql</c>) without being modified, so read-only sessions work before the first
    /// exclusive run upgrades it.
    /// </summary>
    Task<IReadOnlyList<AppliedMigrationRow>> LoadAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Inserts a row, in <paramref name="transaction"/> when one is given — that is how a transactional step's row
    /// commits atomically with its writes (the roll-forward, no-repair invariant).
    /// </summary>
    Task InsertAsync(MigrationHistoryRecord historyRow, DbTransaction? transaction,
        CancellationToken cancellationToken);

    /// <summary>Deletes the row with the given rank (resolving a failed migration as retry).</summary>
    Task DeleteAsync(int installedRank, CancellationToken cancellationToken);

    /// <summary>
    /// Marks the row with the given rank as <c>applied</c>, setting its checksum when <paramref name="checksum"/> is
    /// non-null (resolving a failed migration as mark-applied).
    /// </summary>
    Task MarkAppliedAsync(int installedRank, string? checksum, CancellationToken cancellationToken);
}
