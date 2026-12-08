namespace Elarion.Migrations;

/// <summary>
/// Applies the migration plan to a database (ADR-0057/0060/0081): the steps of every source — embedded SQL
/// scripts named <c>V{version}__{description}.sql</c> (versioned, applied once) or
/// <c>R__{description}.sql</c> (repeatable, re-applied whenever its checksum changes), <see cref="ICodeMigration"/>
/// code steps, and EF Core migrations — merged into one version-ordered sequence per <see cref="MigrationStream"/>,
/// each stream with a history of its own and all under one lock, so SQL, code and EF steps interleave within a
/// release (ADR-0143). The streams of modules run in dependency order, the application's stream last; a stream's
/// steps never interleave with another stream's. It is the schema tool of both host tiers:
/// the EF-free (NativeAOT) tier with scripts and code steps, EF applications with EF migrations as a step source.
/// The database-specific work (locking, history-table SQL, SQL execution) is supplied by a provider
/// through <see cref="IMigrationDatabase"/>; the engine here is provider-neutral.
/// </summary>
/// <remarks>
/// <para>
/// Execution uses one dedicated connection guarded by an exclusive migration lock, so concurrent
/// startups serialize and a crashed runner releases the lock with its connection. Each versioned step
/// runs in its own transaction on that connection and its history row commits in that same transaction — a
/// failed transactional step leaves no history row and is simply rerun after it is fixed. There is
/// deliberately no repair command and no undo: roll forward.
/// </para>
/// <para>
/// A script whose leading comment block contains <c>-- elarion: no-transaction</c> runs outside a
/// transaction for DDL a database forbids inside one (PostgreSQL's <c>CREATE INDEX CONCURRENTLY</c>, …).
/// Only such a script can fail half-applied; for a versioned script the runner then records an explicit
/// failed history row and every subsequent run fails closed until <see cref="ResolveFailedAsync"/>
/// decides between retrying and marking the version applied. A failed <em>repeatable</em> script records
/// nothing — repeatables are idempotent by doctrine and their changed checksum was never recorded, so
/// the next run simply retries them. A non-transactional <see cref="ICodeMigration"/> that fails likewise
/// records nothing and is retried (<see cref="MigrationStep.RecordsFailedRow"/>) — it must be idempotent.
/// </para>
/// </remarks>
public interface IMigrationRunner {
    /// <summary>
    /// Validates every stream, then applies all pending steps stream by stream: in each, versioned steps of every
    /// kind in one version order (out-of-order arrivals per <see cref="MigrationOptions.OutOfOrder"/>), repeatable
    /// scripts afterwards in name order when their checksum changed. A step whose
    /// <see cref="MigrationStep.IsAlreadySatisfiedAsync"/> holds is recorded as satisfied without running. A problem
    /// in any stream stops the run before a step runs; a step that fails stops it after the streams before it are
    /// complete.
    /// </summary>
    /// <returns>The steps recorded by this run, in execution order; empty when everything was up to date.</returns>
    /// <exception cref="MigrationException">
    /// A script resource is invalid, an applied script's checksum changed, out-of-order scripts were
    /// found under <see cref="OutOfOrderPolicy.Deny"/>, or a stream's history is ahead of its plan (a downgrade) under
    /// <see cref="AheadOfPlanPolicy.Deny"/>.
    /// </exception>
    /// <exception cref="MigrationFailedStateException">A previous no-transaction migration failed and has not been resolved.</exception>
    /// <exception cref="MigrationExecutionException">A step failed while executing.</exception>
    Task<IReadOnlyList<MigrationStepResult>> MigrateAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Reports, without writing anything: script-resource problems, checksum mismatches against applied
    /// history, unresolved failed migrations, a history ahead of its plan, the scripts a <see cref="MigrateAsync"/> would
    /// apply, and the orphaned streams (<see cref="MigrationValidationResult.Orphaned"/>).
    /// </summary>
    Task<MigrationValidationResult> ValidateAsync(CancellationToken cancellationToken = default);

    /// <summary>Returns the steps a <see cref="MigrateAsync"/> would apply, in execution order, without writing anything.</summary>
    /// <exception cref="MigrationException">A step source reported an invalid step.</exception>
    Task<IReadOnlyList<MigrationStepInfo>> GetPendingAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Marks an existing database as already at <paramref name="version"/>: scripts at or below it are
    /// treated as applied and never run. Allowed only while the history is empty — baselining is an
    /// explicit adoption step, never an automatic fallback.
    /// </summary>
    /// <param name="version">The version the existing schema corresponds to, e.g. <c>"20260713093000"</c> or <c>"1.2"</c>.</param>
    /// <param name="description">Optional description recorded on the baseline row; defaults to <c>baseline</c>.</param>
    /// <param name="stream">
    /// The <see cref="MigrationStream"/> to baseline (ADR-0143): its history must be empty, and only its steps are
    /// affected. <see langword="null"/>, the default, is the application's stream.
    /// </param>
    /// <param name="cancellationToken">Cancels waiting for the lock or the write.</param>
    /// <exception cref="MigrationException">The version is malformed, the stream is unknown, or its history is not empty.</exception>
    Task BaselineAsync(string version, string? description = null, string? stream = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Resolves the failed history row of a no-transaction migration: <see cref="ResolveAction.Retry"/>
    /// deletes the row so the next <see cref="MigrateAsync"/> reruns the (fixed, idempotent) script;
    /// <see cref="ResolveAction.MarkApplied"/> declares the version applied — after the schema was
    /// completed by hand — and re-checksums the row against the current script content.
    /// </summary>
    /// <param name="version">The version of the failed migration, as reported by the fail-closed error.</param>
    /// <param name="action">The resolution to apply.</param>
    /// <param name="stream">
    /// The <see cref="MigrationStream"/> whose history holds the failed row, as the error names it
    /// (<see cref="MigrationFailedStateException.Stream"/>); <see langword="null"/>, the default, is the application's.
    /// </param>
    /// <param name="cancellationToken">Cancels waiting for the lock or the write.</param>
    /// <exception cref="MigrationException">The stream is unknown, or no failed migration with that version exists in its history.</exception>
    Task ResolveFailedAsync(string version, ResolveAction action, string? stream = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs every repeatable step of every stream again, whether or not it changed: the SQL <c>R__</c> scripts and the
    /// <see cref="IRequiredData"/>, under the lock, stream by stream, each recorded like a run of <see cref="MigrateAsync"/>.
    /// It is the second half of how the test fixture returns a database to the state the plan leaves (ADR-0154): the
    /// fixture empties the tables, and this writes the required data again. Nothing versioned runs here.
    /// </summary>
    /// <returns>The steps recorded, in execution order.</returns>
    /// <exception cref="MigrationException">
    /// A stream is invalid, or a versioned step or a baseline script is pending: migrate the database first.
    /// </exception>
    /// <exception cref="MigrationFailedStateException">A previous no-transaction migration failed and has not been resolved.</exception>
    /// <exception cref="MigrationExecutionException">A step failed while executing.</exception>
    /// <exception cref="NotSupportedException">The runner is not the framework's.</exception>
    Task<IReadOnlyList<MigrationStepResult>> RunRepeatableStepsAsync(CancellationToken cancellationToken = default) {
        throw new NotSupportedException($"{GetType().Name} does not run the repeatable steps on their own.");
    }

    /// <summary>
    /// Describes the plan without reading a database: every stream in the order it runs, the application's last, with
    /// where its history lives and every step it holds, applied or not, in the order of the plan. The database
    /// commands read it to name the history tables and to record the steps a schema snapshot was written from
    /// (ADR-0150).
    /// </summary>
    /// <exception cref="MigrationException">A step source reported an invalid step.</exception>
    /// <exception cref="NotSupportedException">The runner is not the framework's and does not describe its plan.</exception>
    IReadOnlyList<MigrationStreamInfo> DescribePlan() {
        throw new NotSupportedException($"{GetType().Name} does not describe its plan.");
    }

    /// <summary>
    /// The history tables in the database that no stream of the plan keeps its history in, without writing anything:
    /// the streams of modules the application no longer composes. An orphaned stream is not a problem; its schema and
    /// data stay on purpose, so that a module composed again resumes from its recorded history. Every stream of the
    /// plan counts as composed, both sets of steps on a store per tenant. The default finds none.
    /// </summary>
    Task<IReadOnlyList<MigrationHistoryLocation>> FindOrphanedStreamsAsync(CancellationToken cancellationToken = default) {
        return Task.FromResult<IReadOnlyList<MigrationHistoryLocation>>([]);
    }

    /// <summary>
    /// Drops the orphaned stream recorded in <paramref name="schema"/>, under the exclusive migration lock: the schema
    /// with its tables, data and history where the database has schemas, the history table alone where it has none
    /// (SQLite). The deliberate operator step behind <c>db drop-stream</c>; nothing drops an orphaned stream on its own.
    /// </summary>
    /// <param name="schema">The schema the orphaned stream's history is recorded in.</param>
    /// <param name="cancellationToken">Cancels waiting for the lock or the drop.</param>
    /// <returns>Whether the stream's tables and data were dropped with its history; <see langword="false"/> when only the history was.</returns>
    /// <exception cref="MigrationException">
    /// A stream of the plan keeps its history in <paramref name="schema"/> (the module is composed, switched off or
    /// not), or no history is recorded there.
    /// </exception>
    /// <exception cref="NotSupportedException">The runner is not the framework's.</exception>
    Task<bool> DropStreamAsync(string schema, CancellationToken cancellationToken = default) {
        throw new NotSupportedException($"{GetType().Name} does not drop orphaned migration streams.");
    }
}

/// <summary>One stream of the plan as <see cref="IMigrationRunner.DescribePlan"/> describes it.</summary>
public sealed record MigrationStreamInfo {
    /// <summary>The stream's name; <see langword="null"/> for the application's stream.</summary>
    public string? Name { get; init; }

    /// <summary>The stream's schema; <see langword="null"/> when it has none.</summary>
    public string? Schema { get; init; }

    /// <summary>Where the stream's history table lives.</summary>
    public required MigrationHistoryLocation History { get; init; }

    /// <summary>The set of steps the stream belongs to (ADR-0160).</summary>
    public MigrationStore Store { get; init; } = MigrationStore.Tenant;

    /// <summary>
    /// Every step of the stream, in the order of the plan: its baseline scripts, its versioned steps by version, then
    /// its repeatable scripts by name.
    /// </summary>
    public IReadOnlyList<MigrationStepInfo> Steps { get; init; } = [];
}
