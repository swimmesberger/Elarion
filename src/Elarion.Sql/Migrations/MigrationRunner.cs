using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Elarion.Migrations;

/// <summary>
/// The database-neutral <see cref="IMigrationRunner"/> (ADR-0060, ADR-0081, ADR-0143): merges the steps of every
/// source into one plan of migration streams — each stream version-ordered with a history of its own, the streams
/// in dependency order and the application's last — and owns the roll-forward execution policy, driving a database
/// <see cref="IMigrationDatabase"/> provider for the lock, the history-table SQL, and SQL execution. A
/// transactional step runs in a transaction on the plan's connection and its history row commits in that same
/// transaction, so a failed step leaves no trace and needs no repair. One that did not get a lock in time, or lost a
/// deadlock, runs again after a pause (ADR-0264).
/// <para>
/// This class is the extension point for provider convenience façades (e.g.
/// <c>PostgreSqlMigrationRunner</c>): a subclass wires a provider-specific <see cref="IMigrationDatabase"/>
/// and its options into the base constructor. Construct it directly with any provider otherwise.
/// </para>
/// </summary>
public class MigrationRunner : IMigrationRunner {
    private readonly IMigrationDatabase _database;
    private readonly MigrationOptions _options;
    private readonly ILogger _logger;
    private readonly IServiceProvider _services;
    private readonly IReadOnlyList<IMigrationStepSource> _sources;
    private readonly MigrationStreamSet _streams;
    private readonly MigrationStore? _store;

    /// <summary>Creates a runner over the given database provider and options.</summary>
    /// <param name="database">The database-specific provider supplying locking, history SQL, and execution.</param>
    /// <param name="options">The migration options (step sources, streams, out-of-order policy, timeouts).</param>
    /// <param name="logger">Optional logger; a null logger is used when omitted.</param>
    /// <param name="services">
    /// The provider steps resolve their scoped services from (a fresh scope per step); omitted, steps see an
    /// empty provider — fine for pure SQL plans.
    /// </param>
    /// <param name="additionalSources">Step sources beyond those carried by <paramref name="options"/> (the DI path adds the registered ones).</param>
    /// <param name="additionalStreams">
    /// Migration streams beyond those carried by <paramref name="options"/> (the DI path adds the registered ones, which
    /// include the streams the generated bootstrapper registers for modules).
    /// </param>
    /// <param name="store">
    /// The one set of steps this runner runs (ADR-0160): the streams of <see cref="MigrationStore.Own"/> on the
    /// application's own store, those of <see cref="MigrationStore.Every"/> on the others. <see langword="null"/>, the default,
    /// runs both on one database. Every stream still takes part in deciding which stream a step belongs to.
    /// </param>
    /// <exception cref="MigrationException">A stream is malformed, named twice, or shares its history with another.</exception>
    public MigrationRunner(IMigrationDatabase database, MigrationOptions options, ILogger? logger = null,
        IServiceProvider? services = null, IEnumerable<IMigrationStepSource>? additionalSources = null,
        IEnumerable<MigrationStream>? additionalStreams = null, MigrationStore? store = null) {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(options);
        _database = database;
        _store = store;
        _options = options;
        _logger = logger ?? NullLogger.Instance;
        _services = services ?? EmptyServiceProvider.Instance;

        _streams = MigrationStreamSet.Create(
            [.. options.Streams, .. additionalStreams ?? []], options.HistoryTableName);

        // The scripts in the streams' scopes are discovered beside the configured script sources, in one pass, so a
        // resource that both cover is read once.
        var scriptSources = options.ScriptSources.Concat(_streams.ScriptSources).ToList();
        var sources = new List<IMigrationStepSource>();
        if (scriptSources.Count > 0) sources.Add(new ScriptStepSource(scriptSources));

        sources.AddRange(options.StepSources);
        if (additionalSources is not null) sources.AddRange(additionalSources);

        _sources = sources;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MigrationStepResult>> MigrateAsync(CancellationToken cancellationToken = default) {
        var applied = await ApplyPendingAsync(cancellationToken);
        await _database.RefreshAsync(cancellationToken);
        return applied;
    }

    private async Task<IReadOnlyList<MigrationStepResult>> ApplyPendingAsync(CancellationToken cancellationToken) {
        var catalog = DiscoverOrThrow();

        await using var session = await _database.ConnectAsync(true, cancellationToken);
        await session.BeginPlanAsync(SessionPlan(), cancellationToken);

        // Every stream is planned and checked before any step runs: a stream that is blocked stops the whole plan, so
        // no stream runs ahead of a problem the operator has to see first. The histories are read after the lock is
        // held: an instance that waited behind another runner sees its records and no-ops.
        var planner = new StreamPlanner(session, catalog);
        var runs = new List<(PlannedStream Stream, IMigrationHistory History, int NextRank, MigrationPlan Plan)>();
        foreach (var stream in InSet(catalog)) {
            await session.EnterStreamAsync(stream.Definition.Name, cancellationToken);
            var history = session.GetHistory(stream.Definition.Location);
            await history.EnsureTableAsync(cancellationToken);
            var rows = await history.LoadAsync(cancellationToken);
            var nextRank = rows.Count == 0 ? 1 : rows.Max(r => r.InstalledRank) + 1;
            runs.Add((stream, history, nextRank, await planner.PlanAsync(stream, rows, cancellationToken)));
        }

        foreach (var run in runs)
            ThrowIfBlocked(run.Stream.Definition, run.Plan);

        // Stream by stream, never interleaved: a step that fails stops the run, and every stream before it is complete.
        var applied = new List<MigrationStepResult>();
        foreach (var (stream, history, firstRank, plan) in runs) {
            await session.EnterStreamAsync(stream.Definition.Name, cancellationToken);
            var nextRank = firstRank;
            if (plan.PendingBaseline is not null)
                applied.Add(plan.AdoptsBaseline
                    ? await AdoptAsync(history, plan.PendingBaseline, nextRank++, cancellationToken)
                    : await ApplyAsync(session, history, plan.PendingBaseline, nextRank++, cancellationToken));

            foreach (var planned in plan.PendingVersioned.Concat(plan.PendingRepeatable)) {
                if (plan.OutOfOrder.Contains(planned))
                    _logger.LogWarning(
                        "Applying migration {StepName} of {Stream} out of order: version {Version} is below an already-applied version.",
                        planned.Step.Name, stream.Definition.DisplayName, planned.Version!.Text);

                applied.Add(await ApplyAsync(session, history, planned, nextRank++, cancellationToken));
            }

            await session.CompleteStreamAsync(stream.Definition.Name, cancellationToken);
            if (StreamCompleted is { } completed) await completed(stream.Definition.Name, cancellationToken);
        }

        await session.EndPlanAsync(cancellationToken);
        // Valid: a store brings its steps when something uses it (ADR-0306), and a host may use none yet, or none any more.
        if (_sources.Count == 0)
            _logger.LogInformation(
                "The migration plan has no steps. They come from options.AddScripts(assembly, resourceNamePrefix), a registered ICodeMigration, a module's schema, or a store the application uses.");
        else if (applied.Count == 0)
            _logger.LogInformation("Schema is up to date; no migrations to apply.");
        else
            _logger.LogInformation("Recorded {Count} migration step(s).", applied.Count);

        return applied;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MigrationStepResult>> RunRepeatableStepsAsync(
        CancellationToken cancellationToken = default) {
        var catalog = DiscoverOrThrow();

        await using var session = await _database.ConnectAsync(true, cancellationToken);
        await session.BeginPlanAsync(SessionPlan(), cancellationToken);
        var planner = new StreamPlanner(session, catalog);
        var runs = new List<(PlannedStream Stream, IMigrationHistory History, int NextRank)>();
        foreach (var stream in InSet(catalog)) {
            await session.EnterStreamAsync(stream.Definition.Name, cancellationToken);
            var history = session.GetHistory(stream.Definition.Location);
            await history.EnsureTableAsync(cancellationToken);
            var rows = await history.LoadAsync(cancellationToken);
            var plan = await planner.PlanAsync(stream, rows, cancellationToken);
            ThrowIfBlocked(stream.Definition, plan);
            if (plan.PendingBaseline is not null || plan.PendingVersioned.Count > 0)
                throw new MigrationException(
                    $"{stream.Definition.DisplayName} has pending versioned steps "
                    + $"({string.Join(", ", plan.Pending.Where(p => p.Version is not null).Select(p => p.Step.Name))}); "
                    + "migrate the database before its repeatable steps run on their own.");

            runs.Add((stream, history, rows.Count == 0 ? 1 : rows.Max(r => r.InstalledRank) + 1));
        }

        var applied = new List<MigrationStepResult>();
        foreach (var (stream, history, firstRank) in runs) {
            await session.EnterStreamAsync(stream.Definition.Name, cancellationToken);
            var nextRank = firstRank;
            foreach (var planned in stream.Steps.Repeatable)
                applied.Add(await ApplyAsync(session, history, planned, nextRank++, cancellationToken));
            await session.CompleteStreamAsync(stream.Definition.Name, cancellationToken);
        }

        await session.EndPlanAsync(cancellationToken);
        _logger.LogInformation("Ran {Count} repeatable step(s) again.", applied.Count);
        return applied;
    }

    /// <inheritdoc />
    public async Task<MigrationValidationResult> ValidateAsync(CancellationToken cancellationToken = default) {
        var catalog = MigrationCatalog.Build(_sources, _streams, _services);

        await using var session = await _database.ConnectAsync(false, cancellationToken);
        await session.BeginPlanAsync(SessionPlan(), cancellationToken);
        var errors = new List<MigrationValidationError>(catalog.Errors);
        var pending = new List<MigrationStepInfo>();
        var planner = new StreamPlanner(session, catalog);
        foreach (var stream in InSet(catalog)) {
            var definition = stream.Definition;
            await session.EnterStreamAsync(definition.Name, cancellationToken);
            var rows = await LoadIfExistsAsync(session.GetHistory(definition.Location), cancellationToken);
            var plan = await planner.PlanAsync(stream, rows, cancellationToken);
            errors.AddRange(plan.Errors.Select(error => Tag(definition, error)));
            foreach (var row in plan.FailedRows)
                errors.Add(new MigrationValidationError {
                    StepName = row.StepName,
                    Stream = definition.Name,
                    Message = FailedRowMessage(definition, row)
                });

            if (_options.OutOfOrder == OutOfOrderPolicy.Deny)
                foreach (var planned in plan.OutOfOrder)
                    errors.Add(new MigrationValidationError {
                        StepName = planned.Step.Name,
                        Stream = definition.Name,
                        Message = OutOfOrderMessage(definition, planned)
                    });

            if (_options.AheadOfPlan == AheadOfPlanPolicy.Deny && plan.Ahead is { } ahead)
                errors.Add(new MigrationValidationError {
                    StepName = ahead.StepName,
                    Stream = definition.Name,
                    Message = AheadMessage(definition, plan)
                });

            pending.AddRange(plan.Pending.Select(p => p.ToInfo()));
        }

        var orphaned = await FindOrphansAsync(session, cancellationToken);
        return new MigrationValidationResult { Errors = errors, Pending = pending, Orphaned = orphaned };
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MigrationHistoryLocation>> FindOrphanedStreamsAsync(
        CancellationToken cancellationToken = default) {
        await using var session = await _database.ConnectAsync(false, cancellationToken);
        return await FindOrphansAsync(session, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<bool> DropStreamAsync(string schema, CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrWhiteSpace(schema);

        // Every stream of the plan, both sets on a store per tenant: a module that is composed keeps its data on
        // purpose, switched off or not, so only a stream the application no longer composes is dropped.
        if (_streams.Ordered.FirstOrDefault(s => SameSchema(s.Location.Schema, schema)) is { } composed)
            throw new MigrationException(
                $"{char.ToUpperInvariant(composed.DisplayName[0])}{composed.DisplayName[1..]} keeps its history in "
                + $"schema '{schema}': the module is composed, and a composed module keeps its data even while it is "
                + "switched off. Only a stream the application no longer composes can be dropped.");

        await using var session = await _database.ConnectAsync(true, cancellationToken);
        var histories = (await FindOrphansAsync(session, cancellationToken))
            .Where(location => SameSchema(location.Schema, schema))
            .ToList();
        if (histories.Count == 0)
            throw new MigrationException(
                $"No migration history is recorded in schema '{schema}'; there is no stream to drop there.");

        var dataDropped = true;
        foreach (var history in histories)
            dataDropped &= await DropOrphanedStreamAsync(session, history, cancellationToken);

        return dataDropped;
    }

    /// <summary>
    /// Drops one orphaned stream recorded at <paramref name="history"/>, under the plan's exclusive lock: everything
    /// <c>db drop-stream</c> removes for a module the application no longer composes happens here: the provider drops the
    /// schema and, where the host gives each module a role (UseModuleRoles), the module's database role (ADR-0172).
    /// </summary>
    /// <returns>Whether the stream's tables and data were dropped with its history.</returns>
    private async Task<bool> DropOrphanedStreamAsync(IMigrationSession session, MigrationHistoryLocation history,
        CancellationToken cancellationToken) {
        var dataDropped = await session.DropStreamAsync(history, cancellationToken);
        _logger.LogWarning(
            dataDropped
                ? "Dropped the orphaned migration stream recorded in {History} with its schema and data."
                : "Dropped the history of the orphaned migration stream recorded in {History}; its tables stay.",
            history.ToString());
        return dataDropped;
    }

    // The history tables in the database that no stream of the plan keeps its history in: every stream counts, both
    // sets on a store per tenant, since a stream of the other set is composed all the same.
    private async Task<IReadOnlyList<MigrationHistoryLocation>> FindOrphansAsync(IMigrationSession session,
        CancellationToken cancellationToken) {
        var known = _streams.Ordered.Select(s => s.Location).ToList();
        var orphans = new List<MigrationHistoryLocation>();
        foreach (var table in known.Select(l => l.TableName).Distinct(StringComparer.OrdinalIgnoreCase)) {
            foreach (var found in await session.FindHistoriesAsync(table, cancellationToken))
                if (!known.Any(location => SameSchema(location.Schema, found.Schema)
                                           && string.Equals(location.TableName, found.TableName,
                                               StringComparison.OrdinalIgnoreCase)))
                    orphans.Add(found);
        }

        return orphans;
    }

    // Case-insensitive on purpose: a match the database would tell apart only by case is treated as composed, the safe
    // side for a command that drops data.
    private static bool SameSchema(string? left, string? right) {
        return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MigrationStepInfo>> GetPendingAsync(CancellationToken cancellationToken = default) {
        var catalog = DiscoverOrThrow();

        await using var session = await _database.ConnectAsync(false, cancellationToken);
        await session.BeginPlanAsync(SessionPlan(), cancellationToken);
        var pending = new List<MigrationStepInfo>();
        var planner = new StreamPlanner(session, catalog);
        foreach (var stream in InSet(catalog)) {
            await session.EnterStreamAsync(stream.Definition.Name, cancellationToken);
            var rows = await LoadIfExistsAsync(session.GetHistory(stream.Definition.Location), cancellationToken);
            var plan = await planner.PlanAsync(stream, rows, cancellationToken);
            pending.AddRange(plan.Pending.Select(p => p.ToInfo()));
        }

        return pending;
    }

    /// <inheritdoc />
    public async Task BaselineAsync(string version, string? description = null, string? stream = null,
        CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        if (!MigrationVersion.TryParse(version, out var parsed))
            throw new MigrationException(
                $"Baseline version '{version}' is malformed; expected numeric segments separated by '.' or '_'.");

        var definition = FindInSet(stream);
        await using var session = await _database.ConnectAsync(true, cancellationToken);
        await session.BeginPlanAsync(SessionPlan(), cancellationToken);
        await session.EnterStreamAsync(definition.Name, cancellationToken);
        var history = session.GetHistory(definition.Location);
        await history.EnsureTableAsync(cancellationToken);
        var rows = await history.LoadAsync(cancellationToken);
        if (rows.Count > 0)
            throw new MigrationException(
                $"Cannot baseline {definition.DisplayName} at version {parsed.Text}: its history table already has "
                + $"{rows.Count} row(s). Baselining is only for adopting an existing database before its first migration run.");

        await history.InsertAsync(
            new MigrationHistoryRecord {
                InstalledRank = 1,
                Kind = MigrationOutcomes.Baseline,
                Version = parsed.Text,
                Description = description ?? "baseline",
                StepName = $"baseline {parsed.Text}",
                Checksum = null,
                Outcome = MigrationOutcomes.Baseline,
                DurationMs = 0
            },
            null,
            cancellationToken);
        _logger.LogInformation("Baselined the schema history of {Stream} at version {Version}.",
            definition.DisplayName, parsed.Text);
    }

    /// <inheritdoc />
    public async Task ResolveFailedAsync(string version, ResolveAction action, string? stream = null,
        CancellationToken cancellationToken = default) {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        if (!MigrationVersion.TryParse(version, out var parsed))
            throw new MigrationException(
                $"Version '{version}' is malformed; expected numeric segments separated by '.' or '_'.");

        var definition = FindInSet(stream);
        var steps = MigrationCatalog.Build(_sources, _streams, _services).Streams
            .First(s => s.Definition == definition).Steps;

        await using var session = await _database.ConnectAsync(true, cancellationToken);
        await session.BeginPlanAsync(SessionPlan(), cancellationToken);
        await session.EnterStreamAsync(definition.Name, cancellationToken);
        var history = session.GetHistory(definition.Location);
        await history.EnsureTableAsync(cancellationToken);
        var rows = await history.LoadAsync(cancellationToken);
        var failed = rows.FirstOrDefault(row =>
            row.Outcome == MigrationOutcomes.Failed
            && row.Version is not null
            && MigrationVersion.TryParse(row.Version, out var rowVersion)
            && rowVersion.Equals(parsed));
        if (failed is null)
            throw new MigrationException(
                $"No failed migration with version {parsed.Text} exists in the history of {definition.DisplayName}.");

        if (action == ResolveAction.Retry) {
            await history.DeleteAsync(failed.InstalledRank, cancellationToken);
            _logger.LogInformation(
                "Resolved failed migration {StepName} (version {Version}) of {Stream} as Retry; the next migrate reruns it.",
                failed.StepName, parsed.Text, definition.DisplayName);
        }
        else {
            var planned = steps.Versioned.FirstOrDefault(p => p.Version!.Equals(parsed));
            await history.MarkAppliedAsync(failed.InstalledRank, planned?.Step.Checksum, cancellationToken);
            _logger.LogInformation(
                "Resolved failed migration {StepName} (version {Version}) of {Stream} as MarkApplied.",
                failed.StepName, parsed.Text, definition.DisplayName);
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<MigrationStreamInfo> DescribePlan() {
        var catalog = DiscoverOrThrow();
        return [
            .. InSet(catalog).Select(stream => new MigrationStreamInfo {
                Name = stream.Definition.Name,
                Schema = stream.Definition.Location.Schema,
                History = stream.Definition.Location,
                Store = stream.Definition.Store,
                Steps = [
                    .. stream.Steps.Baselines
                        .Concat(stream.Steps.Versioned)
                        .Concat(stream.Steps.Repeatable)
                        .Select(step => step.ToInfo())
                ]
            })
        ];
    }

    /// <summary>
    /// Called after each stream of a <see cref="MigrateAsync"/> run is complete, with the stream's name
    /// (<see langword="null"/> for the application's), while the run still holds the lock. <c>db snapshot</c> uses it
    /// to learn which stream created a table.
    /// </summary>
    internal Func<string?, CancellationToken, Task>? StreamCompleted { get; set; }

    /// <summary>
    /// The streams this runner runs; <see langword="null"/>, the default, runs every stream of its set. As with the set,
    /// every stream still takes part in deciding which stream a step belongs to. <c>db dump --adopted</c> uses it to
    /// repeat on a throwaway database what a database went through that is older than a store's stream.
    /// </summary>
    internal Predicate<PlannedStreamDefinition>? OnlyStreams { get; set; }

    /// <summary>The histories of the plan that record at least one step on the database.</summary>
    internal async Task<IReadOnlyList<MigrationHistoryLocation>> FindRecordedHistoriesAsync(
        CancellationToken cancellationToken) {
        var catalog = DiscoverOrThrow();
        await using var session = await _database.ConnectAsync(false, cancellationToken);
        await session.BeginPlanAsync(SessionPlan(), cancellationToken);
        var recorded = new List<MigrationHistoryLocation>();
        foreach (var stream in InSet(catalog)) {
            await session.EnterStreamAsync(stream.Definition.Name, cancellationToken);
            var rows = await LoadIfExistsAsync(session.GetHistory(stream.Definition.Location), cancellationToken);
            if (rows.Count > 0) recorded.Add(stream.Definition.Location);
        }

        return recorded;
    }

    /// <summary>The set of steps this runner runs; <see langword="null"/> for both.</summary>
    internal MigrationStore? Store => _store;

    // What the session learns of the plan before an operation touches a history (ADR-0172).
    private MigrationSessionPlan SessionPlan() {
        return new MigrationSessionPlan {
            Streams = [
                .. _streams.Ordered.Select(stream => new MigrationSessionStream {
                    Name = stream.Name,
                    Schema = stream.Location.Schema,
                    ReadSurface = stream.ReadSurface ?? [],
                    Store = stream.Store,
                    Runs = Runs(stream)
                })
            ]
        };
    }

    // The streams of the runner's set, in run order: every stream when it runs both.
    private IEnumerable<PlannedStream> InSet(MigrationCatalog catalog) {
        return catalog.Streams.Where(s => Runs(s.Definition));
    }

    private bool Runs(PlannedStreamDefinition stream) {
        return (_store is not { } store || stream.Store == store) && (OnlyStreams?.Invoke(stream) ?? true);
    }

    private PlannedStreamDefinition FindInSet(string? name) {
        var definition = _streams.Find(name);
        if (_store is { } store && definition.Store != store)
            throw new MigrationException(
                $"{char.ToUpperInvariant(definition.DisplayName[0])}{definition.DisplayName[1..]} is a stream of the "
                + $"{Describe(definition.Store)}; this runner runs those of the {Describe(store)}.");

        return definition;
    }

    private static string Describe(MigrationStore store) {
        return store == MigrationStore.Own ? "application's own store" : "other stores";
    }

    private static async Task<IReadOnlyList<AppliedMigrationRow>> LoadIfExistsAsync(IMigrationHistory history,
        CancellationToken cancellationToken) {
        return await history.ExistsAsync(cancellationToken)
            ? await history.LoadAsync(cancellationToken)
            : [];
    }

    private MigrationCatalog DiscoverOrThrow() {
        var catalog = MigrationCatalog.Build(_sources, _streams, _services);
        if (catalog.Errors.Count > 0)
            throw new MigrationException(
                "Migration step validation failed:\n" +
                string.Join("\n", catalog.Errors.Select(e => "- " + e.Message)));

        return catalog;
    }

    private void ThrowIfBlocked(PlannedStreamDefinition stream, MigrationPlan plan) {
        if (plan.FailedRows.Count > 0) {
            var row = plan.FailedRows[0];
            throw new MigrationFailedStateException(row.Version ?? "", row.StepName, FailedRowMessage(stream, row),
                stream.Name);
        }

        if (plan.Errors.Count > 0)
            throw new MigrationException(
                "Migration validation failed:\n" +
                string.Join("\n", plan.Errors.Select(e => "- " + Tag(stream, e).Message)));

        if (_options.AheadOfPlan == AheadOfPlanPolicy.Deny && plan.Ahead is not null)
            throw new MigrationException(
                "Downgrade refused (AheadOfPlanPolicy.Deny):\n- " + AheadMessage(stream, plan));

        if (_options.OutOfOrder == OutOfOrderPolicy.Deny && plan.OutOfOrder.Count > 0)
            throw new MigrationException(
                "Out-of-order migrations denied (OutOfOrderPolicy.Deny):\n"
                + string.Join("\n", plan.OutOfOrder.Select(p => "- " + OutOfOrderMessage(stream, p))));
    }

    // A problem of a stream other than the application's says which stream it is in.
    private static MigrationValidationError Tag(PlannedStreamDefinition stream, MigrationValidationError error) {
        return stream.Name is null
            ? error
            : error with { Stream = stream.Name, Message = $"Migration stream '{stream.Name}': {error.Message}" };
    }

    /// <summary>
    /// Records a baseline script that did not run, because EF Core already brought the database to its state (ADR-0330). The
    /// row is the one the script writes when it runs, so later runs treat both databases alike.
    /// </summary>
    private async Task<MigrationStepResult> AdoptAsync(IMigrationHistory history, PlannedStep baseline, int installedRank,
        CancellationToken cancellationToken) {
        await history.InsertAsync(Row(baseline, installedRank, MigrationOutcomes.Baseline, 0), null, cancellationToken);
        _logger.LogInformation(
            "Recorded {Stream} as at version {Version} without running {StepName}: EF Core's history lists every migration the script stands for.",
            StreamName(baseline), baseline.Version!.Text, baseline.Step.Name);
        return new MigrationStepResult {
            Step = baseline.ToInfo(), Outcome = MigrationOutcome.Satisfied, Duration = TimeSpan.Zero
        };
    }

    private async Task<MigrationStepResult> ApplyAsync(IMigrationSession session, IMigrationHistory history,
        PlannedStep planned, int installedRank, CancellationToken cancellationToken) {
        var step = planned.Step;
        _logger.LogInformation("Applying migration {StepName} ({Kind}) of {Stream}…", step.Name, step.Kind,
            StreamName(planned));

        for (var run = 1;; run++) {
            // The duration is the run's that applied the step, without the runs and the pauses before it.
            var stopwatch = Stopwatch.StartNew();
            MigrationLockConflict conflict;
            try {
                var outcome = await RunStepInScopeAsync(session, history, planned, installedRank, stopwatch,
                    cancellationToken);
                _logger.LogInformation("Migration {StepName} {Outcome} in {DurationMs} ms.", step.Name,
                    MigrationOutcomes.ToWire(outcome), stopwatch.ElapsedMilliseconds);
                return new MigrationStepResult {
                    Step = planned.ToInfo(), Outcome = outcome, Duration = stopwatch.Elapsed
                };
            }
            catch (Exception ex) when (ex is not MigrationException and not OperationCanceledException) {
                // The database rolled the step back, so running it again is what the next start would do. Outside a
                // transaction only the session can tell which statement may run again, and it already did that.
                if (session.FindLockConflict(ex) is not { } found || !step.UseTransaction || run == RepeatedRuns.Max)
                    throw new MigrationExecutionException(step.Name,
                        FailureMessage(planned, ex, session.FindLockConflict(ex), run), ex);

                conflict = found;
            }

            await RepeatedRuns.PauseAsync(DisplayName(planned), conflict, run, _options.Time, _logger, cancellationToken);
        }
    }

    // A fresh scope per run: scoped services (a DbContext, an ISqlSession) never leak between steps, nor from a run that
    // was rolled back into the next.
    private async Task<MigrationOutcome> RunStepInScopeAsync(IMigrationSession session, IMigrationHistory history,
        PlannedStep planned, int installedRank, Stopwatch stopwatch, CancellationToken cancellationToken) {
        await using var scope = AsyncScope();
        return await RunStepAsync(session, history, planned, scope.ServiceProvider, installedRank, stopwatch,
            cancellationToken);
    }

    private async Task<MigrationOutcome> RunStepAsync(IMigrationSession session, IMigrationHistory history,
        PlannedStep planned, IServiceProvider services, int installedRank, Stopwatch stopwatch,
        CancellationToken cancellationToken) {
        var step = planned.Step;

        // Repeatables have no "already done" notion beyond their checksum; versioned steps may declare one.
        if (planned.Version is not null
            && await step.IsAlreadySatisfiedAsync(new MigrationStepContext(step, services, session, null),
                cancellationToken)) {
            await history.InsertAsync(
                Row(planned, installedRank, MigrationOutcomes.Satisfied, stopwatch.ElapsedMilliseconds), null,
                cancellationToken);
            return MigrationOutcome.Satisfied;
        }

        if (step.UseTransaction) {
            // The history row commits atomically with the step — the no-repair invariant. A throw leaves the
            // transaction uncommitted; disposing it rolls the step and its row back together. A baseline script's
            // row says baseline: it marks the versions it stands for as present, like BaselineAsync's row.
            var isBaseline = step is ScriptMigrationStep { IsBaseline: true };
            await using var transaction = await session.Connection.BeginTransactionAsync(cancellationToken);
            await session.BeginStepAsync(
                new MigrationSessionStep { DisplayName = DisplayName(planned), Transaction = transaction },
                cancellationToken);
            await step.ExecuteAsync(new MigrationStepContext(step, services, session, transaction), cancellationToken);
            await history.InsertAsync(
                Row(planned, installedRank, isBaseline ? MigrationOutcomes.Baseline : MigrationOutcomes.Applied,
                    stopwatch.ElapsedMilliseconds), transaction, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return isBaseline ? MigrationOutcome.Baseline : MigrationOutcome.Applied;
        }

        var sessionStep = new MigrationSessionStep { DisplayName = DisplayName(planned) };
        try {
            await session.BeginStepAsync(sessionStep, cancellationToken);
            try {
                await step.ExecuteAsync(new MigrationStepContext(step, services, session, null), cancellationToken);
            }
            finally {
                await session.EndStepAsync(sessionStep);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) {
            if (planned.Version is not null && step.RecordsFailedRow
                                            && !LeftNothing(step, session.FindLockConflict(ex)))
                await RecordFailureAsync(history, planned, installedRank, stopwatch, cancellationToken);

            throw;
        }

        await history.InsertAsync(
            Row(planned, installedRank, MigrationOutcomes.Applied, stopwatch.ElapsedMilliseconds), null,
            cancellationToken);
        return MigrationOutcome.Applied;
    }

    private AsyncServiceScopeHolder AsyncScope() {
        return new AsyncServiceScopeHolder(_services);
    }

    private async Task RecordFailureAsync(IMigrationHistory history, PlannedStep planned, int installedRank,
        Stopwatch stopwatch, CancellationToken cancellationToken) {
        try {
            await history.InsertAsync(
                Row(planned, installedRank, MigrationOutcomes.Failed, stopwatch.ElapsedMilliseconds), null,
                cancellationToken);
        }
        catch (Exception recordEx) {
            // The connection may be gone entirely; the original failure is the one worth surfacing.
            _logger.LogError(recordEx, "Failed to record the failed history row for migration {StepName}.",
                planned.Step.Name);
        }
    }

    private static MigrationHistoryRecord Row(PlannedStep planned, int installedRank, string outcome, long durationMs) {
        return new MigrationHistoryRecord {
            InstalledRank = installedRank,
            Kind = planned.Step.Kind,
            Version = planned.Version?.Text,
            Description = planned.Step.Description,
            StepName = planned.Step.Name,
            Checksum = planned.Step.Checksum,
            Outcome = outcome,
            DurationMs = durationMs
        };
    }

    // A script none of whose statements got through left no half-applied schema for a person to look at. Only a script
    // runs all its statements through the session, which is what the session's answer is about.
    private static bool LeftNothing(MigrationStep step, MigrationLockConflict? conflict) {
        return step is ScriptMigrationStep && conflict is { LeavesChanges: false };
    }

    private static string StreamName(PlannedStep planned) {
        return planned.Stream is null ? "the application's stream" : $"stream '{planned.Stream}'";
    }

    private static string DisplayName(PlannedStep planned) {
        return $"Migration '{planned.Step.Name}' of {StreamName(planned)}";
    }

    private static string FailureMessage(PlannedStep planned, Exception ex, MigrationLockConflict? conflict, int run) {
        var step = planned.Step;
        var where = planned.Stream is null ? "" : $" of migration stream '{planned.Stream}'";
        if (conflict is not null) {
            var runs = Math.Max(run, conflict.Runs);
            var reason = $"Migration '{step.Name}'{where} {RepeatedRuns.Reason(conflict)}, "
                         + (runs == 1 ? "in its one run; " : $"in the last of {runs} runs; ");
            if (step.UseTransaction)
                return reason + "every run was rolled back and nothing of it was applied. The next start runs it again. "
                              + $"Cause: {ex.Message}";

            if (LeftNothing(step, conflict))
                return reason + "nothing of it was applied and no history row was recorded. The next start runs it "
                              + $"again. Cause: {ex.Message}";

            if (step.Version is not null && step.RecordsFailedRow)
                return reason + "it runs outside a transaction and may be half-applied, so a failed history row was "
                              + "recorded and subsequent runs fail closed. Resolve it with "
                              + $"{ResolveCall(planned.Stream, planned.Version!.Text)}. Cause: {ex.Message}";

            return reason + "it runs outside a transaction, so what it wrote before remains; nothing was recorded and the "
                          + $"next run retries it, so it must be idempotent. Cause: {ex.Message}";
        }

        if (step.UseTransaction)
            return $"Migration '{step.Name}'{where} failed and was rolled back; no history row was recorded. "
                   + $"Fix the step and rerun. Cause: {ex.Message}";

        if (step.Version is not null && step.RecordsFailedRow)
            return
                $"Migration '{step.Name}'{where} failed while running outside a transaction and may be half-applied; "
                + "a failed history row was recorded and subsequent runs fail closed. Resolve it with "
                + $"{ResolveCall(planned.Stream, planned.Version!.Text)}. Cause: {ex.Message}";

        return $"Migration '{step.Name}'{where} failed while running outside a transaction; nothing was recorded and "
               + "the next run retries it. Its partial writes remain, so it must be idempotent. "
               + $"Cause: {ex.Message}";
    }

    private static string FailedRowMessage(PlannedStreamDefinition stream, AppliedMigrationRow row) {
        var where = stream.Name is null ? "" : $" of migration stream '{stream.Name}'";
        return
            $"Migration '{row.StepName}' (version {row.Version}){where} previously failed while running outside a "
            + $"transaction and may be half-applied. Resolve it with {ResolveCall(stream.Name, row.Version ?? "")} "
            + "before migrating again.";
    }

    private static string ResolveCall(string? stream, string version) {
        return stream is null
            ? $"IMigrationRunner.ResolveFailedAsync(\"{version}\", ResolveAction.Retry | MarkApplied)"
            : $"IMigrationRunner.ResolveFailedAsync(\"{version}\", ResolveAction.Retry | MarkApplied, stream: \"{stream}\")";
    }

    private static string OutOfOrderMessage(PlannedStreamDefinition stream, PlannedStep planned) {
        var where = stream.Name is null ? "" : $" of migration stream '{stream.Name}'";
        return
            $"Migration '{planned.Step.Name}' (version {planned.Version!.Text}){where} is versioned below an already-applied migration.";
    }

    private static string AheadMessage(PlannedStreamDefinition stream, MigrationPlan plan) {
        var row = plan.Ahead!;
        var name = $"{char.ToUpperInvariant(stream.DisplayName[0])}{stream.DisplayName[1..]}";
        var known = plan.NewestKnown is { } newest
            ? $"the newest version this release's plan knows is {newest.Text}"
            : "this release's plan knows no version of it";
        return $"{name} records version {row.Version} ('{row.StepName}'), and {known}: the database was migrated by a "
               + "newer release of this module or application. A downgrade is refused; deploy the release that wrote "
               + $"version {row.Version} or a newer one. (MigrationOptions.AheadOfPlan = AheadOfPlanPolicy.Ignore plans "
               + "the stream without the newer rows, for the deployment that moves a module out of the application's stream.)";
    }

    /// <summary>
    /// Disposes the per-step service scope. A runner built without a service provider has no scope factory;
    /// the holder then hands out the empty provider and disposes nothing.
    /// </summary>
    private sealed class AsyncServiceScopeHolder : IAsyncDisposable {
        private readonly AsyncServiceScope? _scope;

        public AsyncServiceScopeHolder(IServiceProvider services) {
            if (services is EmptyServiceProvider) {
                ServiceProvider = services;
                return;
            }

            _scope = services.CreateAsyncScope();
            ServiceProvider = _scope.Value.ServiceProvider;
        }

        public IServiceProvider ServiceProvider { get; }

        public ValueTask DisposeAsync() {
            return _scope?.DisposeAsync() ?? ValueTask.CompletedTask;
        }
    }
}
