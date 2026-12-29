using System.Reflection;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Migrations;

/// <summary>One assembly whose embedded resources are scanned for migration scripts.</summary>
/// <param name="Assembly">The assembly carrying the embedded <c>.sql</c> resources.</param>
/// <param name="ResourceNamePrefix">
/// Optional ordinal prefix limiting the scan (e.g. <c>"MyApp.Migrations."</c>). Without it every
/// embedded <c>.sql</c> resource of the assembly must be a valid migration script.
/// </param>
public sealed record MigrationScriptSource(Assembly Assembly, string? ResourceNamePrefix);

/// <summary>
/// The database-neutral migration options (ADR-0060, ADR-0081, ADR-0143) — step sources (embedded SQL scripts, code
/// migrations, EF Core migrations), migration streams, history-table name, out-of-order and ahead-of-plan policies, timeouts, and startup application. Used directly by the neutral <c>AddElarionMigrations</c>
/// registration; a provider may still extend it with engine-specific knobs where a separate options type
/// is warranted (a PostgreSQL advisory-lock key is a provider-registration argument, not an option here).
/// </summary>
public class MigrationOptions {
    private readonly List<MigrationScriptSource> _scriptSources = [];
    private readonly List<IMigrationStepSource> _stepSources = [];
    private readonly List<MigrationStream> _streams = [];

    /// <summary>The assemblies scanned for embedded migration scripts, in registration order.</summary>
    public IReadOnlyList<MigrationScriptSource> ScriptSources => _scriptSources;

    /// <summary>The additional step sources (code migrations, EF Core migrations, …), in registration order.</summary>
    public IReadOnlyList<IMigrationStepSource> StepSources => _stepSources;

    /// <summary>
    /// The migration streams added here (ADR-0143). The DI path adds every <see cref="MigrationStream"/> registered as
    /// a service, which is how the generated bootstrapper contributes the streams of the modules that own a schema.
    /// </summary>
    public IReadOnlyList<MigrationStream> Streams => _streams;

    /// <summary>
    /// The name of the history table the runner creates and maintains. A plain identifier. The application's stream
    /// keeps its table in the schema the connection points at (see the provider's schema handling); a module's
    /// stream keeps a table of this name in its own schema (ADR-0143). Defaults to <c>elarion_schema_history</c>.
    /// </summary>
    /// <exception cref="MigrationException">The name is not a plain identifier.</exception>
    public string HistoryTableName {
        get;
        set {
            // Statements hold the name as text, so no other is ever kept.
            var isPlain = value is { Length: > 0 } && (char.IsAsciiLetter(value[0]) || value[0] == '_')
                                                   && value.All(static c => char.IsAsciiLetterOrDigit(c) || c == '_');
            if (!isPlain)
                throw new MigrationException(
                    $"History table name '{value}' is not a plain identifier (letters, digits, underscores, not starting with a digit).");

            field = value;
        }
    } = "elarion_schema_history";

    /// <summary>
    /// What to do with a pending script versioned below an already-applied one. Defaults to
    /// <see cref="OutOfOrderPolicy.Warn"/>: apply, warn, record in true execution order.
    /// </summary>
    public OutOfOrderPolicy OutOfOrder { get; set; } = OutOfOrderPolicy.Warn;

    /// <summary>
    /// What to do with a stream whose history records a version above every version its plan knows: a database a newer
    /// release migrated, which an older release would downgrade. Defaults to <see cref="AheadOfPlanPolicy.Deny"/>.
    /// The one legitimate case is moving a module out of the application's stream (ADR-0143): its old steps leave the
    /// application's stream, and when they were newer than every step that stays, the application's stream looks
    /// ahead. <see cref="AheadOfPlanPolicy.Ignore"/> for that one deployment, or a new step of the application's own,
    /// covers it.
    /// </summary>
    public AheadOfPlanPolicy AheadOfPlan { get; set; } = AheadOfPlanPolicy.Deny;

    /// <summary>
    /// The per-command timeout: a transactional script executes as one command, a
    /// <c>no-transaction</c> script one command per statement. Defaults to <see langword="null"/> — no
    /// timeout — because long-running DDL is normal for migrations. Non-positive values (e.g.
    /// <see cref="Timeout.InfiniteTimeSpan"/>) also mean no timeout.
    /// </summary>
    public TimeSpan? CommandTimeout { get; set; }

    /// <summary>
    /// How long to wait for the migration lock when another runner holds it. Defaults to
    /// <see langword="null"/> — wait indefinitely — so concurrent startups serialize behind a long
    /// migration instead of failing. Non-positive values (e.g. <see cref="Timeout.InfiniteTimeSpan"/>)
    /// also mean wait indefinitely. The locks a step's own statements take are <see cref="StepLockTimeout"/>'s.
    /// </summary>
    public TimeSpan? LockTimeout { get; set; }

    /// <summary>
    /// How long a step waits for each lock its statements request on the plan's connection (ADR-0264, PostgreSQL's
    /// <c>lock_timeout</c>). A schema change that waits behind a long query makes every later query on that table wait
    /// too, so a step that runs out is rolled back, which frees the table, and runs again after a pause: ten runs in all,
    /// then the run fails and nothing of the step is applied.
    /// <para>
    /// Defaults to two seconds: longer than the second PostgreSQL waits before it cancels an autovacuum that is in the
    /// way, shorter than the five seconds a command waits by default. <see langword="null"/> sends no setting, so the
    /// connection's or the role's applies; zero or a negative value waits without limit. A script changes it for itself
    /// with <c>SET LOCAL lock_timeout = '10s'</c> (a plain <c>SET</c> in a <c>no-transaction</c> script). A statement with
    /// <c>CONCURRENTLY</c> outside a transaction waits without limit. PostgreSQL only: on SQLite it has no effect.
    /// </para>
    /// </summary>
    public TimeSpan? StepLockTimeout { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>The clock a provider waits by between the runs of a step.</summary>
    public TimeProvider Time { get; internal set; } = TimeProvider.System;

    /// <summary>
    /// Whether the provider's <c>AddElarion…Migrations</c> also registers the hosted service that runs
    /// <see cref="IMigrationRunner.MigrateAsync"/> before the host reports ready (and fails startup on a
    /// migration error). Defaults to <see langword="true"/>; disable for hosts that invoke the runner
    /// themselves (a deploy tool, a manual gate).
    /// </summary>
    public bool ApplyOnStartup { get; set; } = true;

    /// <summary>
    /// Adds an assembly whose embedded resources are scanned for migration scripts. Every resource
    /// ending in <c>.sql</c> under <paramref name="resourceNamePrefix"/> (or the whole assembly when
    /// omitted) must be a valid <c>V{version}__{description}.sql</c> or <c>R__{description}.sql</c>
    /// script — validation is fail-closed, nothing is silently skipped.
    /// </summary>
    /// <param name="assembly">The assembly carrying the scripts.</param>
    /// <param name="resourceNamePrefix">Optional ordinal resource-name prefix limiting the scan.</param>
    /// <returns>The same options instance for chaining.</returns>
    public MigrationOptions AddScripts(Assembly assembly, string? resourceNamePrefix = null) {
        ArgumentNullException.ThrowIfNull(assembly);
        _scriptSources.Add(new MigrationScriptSource(assembly, resourceNamePrefix));
        return this;
    }

    /// <summary>
    /// Adds a step source whose steps join the plan next to the embedded scripts — the extension point
    /// <c>Elarion.Migrations.EntityFrameworkCore</c> uses to contribute EF Core migrations.
    /// </summary>
    /// <param name="source">The step source.</param>
    /// <returns>The same options instance for chaining.</returns>
    public MigrationOptions AddStepSource(IMigrationStepSource source) {
        ArgumentNullException.ThrowIfNull(source);
        _stepSources.Add(source);
        return this;
    }

    /// <summary>
    /// Adds a migration stream (ADR-0143): the steps inside its scopes run in its own version order and are recorded
    /// in its own history. A host with a generated bootstrapper does not call this for its modules; the bootstrapper
    /// registers their streams.
    /// </summary>
    /// <param name="stream">The stream.</param>
    /// <returns>The same options instance for chaining.</returns>
    public MigrationOptions AddStream(MigrationStream stream) {
        ArgumentNullException.ThrowIfNull(stream);
        _streams.Add(stream);
        return this;
    }

    /// <summary>
    /// Adds code migrations as steps of the plan without dependency injection (see
    /// <see cref="MigrationServiceCollectionExtensions.AddCodeMigration{T}"/> for the DI path).
    /// </summary>
    /// <param name="migrations">The code migrations; each needs a unique <see cref="ICodeMigration.Version"/>.</param>
    /// <returns>The same options instance for chaining.</returns>
    public MigrationOptions AddCodeMigrations(params ICodeMigration[] migrations) {
        ArgumentNullException.ThrowIfNull(migrations);
        return AddStepSource(new CodeMigrationStepSource(migrations));
    }

    /// <summary>
    /// Adds required data as repeatable steps of the plan without dependency injection (ADR-0154; see
    /// <see cref="MigrationServiceCollectionExtensions.AddRequiredData{T}"/> for the DI path).
    /// </summary>
    /// <param name="data">The required data; each type's name must be unique among the stream's repeatable steps.</param>
    /// <returns>The same options instance for chaining.</returns>
    public MigrationOptions AddRequiredData(params IRequiredData[] data) {
        ArgumentNullException.ThrowIfNull(data);
        return AddStepSource(new RequiredDataStepSource(data));
    }
}
