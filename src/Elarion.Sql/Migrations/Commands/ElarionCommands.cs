using System.Globalization;
using System.Text;
using Elarion.Commands;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Elarion.Migrations;

/// <summary>
/// The database commands (ADR-0150). Each builds a service provider of its own from the application's registrations;
/// <c>db snapshot</c> and <c>db dump</c> build a second one whose database registrations point at a throwaway
/// database, so that the whole plan, its code and EF Core steps included, runs there and nowhere else.
/// </summary>
internal static partial class ElarionCommands {
    public const int Success = 0;
    public const int Failure = 1;
    public const int UsageError = 2;

    private const string Usage =
        """
        Elarion commands (dotnet run -- <command>):
          db migrate                     apply every pending step of the migration plan
          db status [--snapshot <file>]  list pending steps and problems; compare the schema snapshot with the
                                         plan, the database and the EF Core models; exit 1 when anything is
                                         pending, stale or drifted
          db snapshot [--output <file>] [--database <connection string>]
                                         migrate a throwaway database with the plan and write the schema
                                         snapshot (elarion-sql-schema.json) from it, with the application's
                                         fixed-text statements described on it (PostgreSQL); report where an
                                         EF Core model differs from it
          db dump [--stream <name>] [--version <v>] [--output <dir or file>] [--database <connection string>]
                  [--tool "<dump tool command line>"] [--adopted]
                                         migrate a throwaway database and write a baseline script of one stream;
                                         --adopted leaves out the tables that a store's stream took over from the
                                         application's own steps
          db reset [--seed] [--force]    drop and recreate the configured database, migrate it, and with --seed
                                         load the seed data (Development only, unless --force)
          db seed [--force]              load the seed data (ISeedData) into the configured database
                                         (Development only, unless --force)
          db drop-stream <schema> [--force]
                                         drop the schema of a stream the application no longer composes, with
                                         its tables, data and history (Development only, unless --force)
          db baseline <version> [--stream <name>] [--description <text>]
                                         mark a database whose schema exists as being at <version>: the steps
                                         at or below it are recorded as applied and never run
          migration add <name> [--stream <name>] [--output <dir>]
                                         write an empty versioned script V{timestamp}__{name}.sql into the
                                         folder the stream reads its scripts from
          migration add <name> --from-dbcontext <context> [--stream <name>] [--kind V|B] [--output <dir>]
                        [--snapshot <file>] [--partial]
                                         write the script that creates the schema of an EF Core context;
                                         refused when it lacks tables the schema snapshot records for the
                                         stream, unless --partial

        On a host with several stores, db migrate, status, seed, reset, drop-stream and baseline take one of
          --store <key>    one store (with Elarion.Tenancy, the id of its tenant)
          --all-stores     every active store
          --own-store      the application's own store (not db reset)
        and without one act on the application's own store and every active one.
        """;

    public static async Task<int?> RunAsync(IServiceCollection services, IHostEnvironment environment,
        IReadOnlyList<string> args, TextWriter output, CancellationToken cancellationToken,
        TimeProvider? time = null) {
        if (args.Count == 0 || args[0] is not ("db" or "migration")) return null;

        CommandLine line;
        try {
            line = CommandLine.Parse(args);
        }
        catch (FormatException ex) {
            await output.WriteLineAsync(ex.Message);
            await output.WriteLineAsync(Usage);
            return UsageError;
        }

        var context = new CommandContext(services, environment, line, output, time ?? TimeProvider.System);
        try {
            return (line.Group, line.Verb) switch {
                ("db", "migrate") => await MigrateAsync(context, cancellationToken),
                ("db", "status") => await StatusAsync(context, cancellationToken),
                ("db", "snapshot") => await SnapshotAsync(context, cancellationToken),
                ("db", "dump") => await DumpAsync(context, cancellationToken),
                ("db", "reset") => await ResetAsync(context, cancellationToken),
                ("db", "seed") => await SeedAsync(context, cancellationToken),
                ("db", "drop-stream") => await DropStreamAsync(context, cancellationToken),
                ("db", "baseline") => await BaselineAsync(context, cancellationToken),
                ("migration", "add") => context.Line.HasOption(FromDbContextOption)
                    ? await AddMigrationFromModelAsync(context, cancellationToken)
                    : await AddMigrationAsync(context, cancellationToken),
                (_, "help" or "--help" or "-h") => await HelpAsync(output, Success),
                _ => await HelpAsync(output, UsageError, $"Unknown command '{string.Join(' ', args)}'.")
            };
        }
        catch (CommandException ex) {
            await output.WriteLineAsync(ex.Message);
            return ex.ExitCode;
        }
        catch (Exception ex) when (ex is MigrationException or InvalidOperationException or IOException
                                       or FormatException or NotSupportedException
                                       or System.Data.Common.DbException) {
            await output.WriteLineAsync($"{line.Group} {line.Verb} failed: {ex.Message}");
            return Failure;
        }
    }

    private static async Task<int> HelpAsync(TextWriter output, int exitCode, string? message = null) {
        if (message is not null) await output.WriteLineAsync(message);
        await output.WriteLineAsync(Usage);
        return exitCode;
    }

    private static async Task<int> MigrateAsync(CommandContext context, CancellationToken cancellationToken) {
        var target = CommandTarget.Read(context.Line);
        context.Line.ExpectNoOther();
        await using var provider = context.BuildProvider();
        await ForEachDatabaseAsync(context, provider, target,
            database => MigrateAsync(context, database.Runner, cancellationToken), cancellationToken);
        return Success;
    }

    private static async Task MigrateAsync(CommandContext context, IMigrationRunner runner,
        CancellationToken cancellationToken) {
        var applied = await runner.MigrateAsync(cancellationToken);
        if (applied.Count == 0) {
            await context.Output.WriteLineAsync("The database is up to date; nothing to apply.");
        }
        else {
            foreach (var step in applied)
                await context.Output.WriteLineAsync(
                    $"{Outcome(step.Outcome),-9} {StreamLabel(step.Step.Stream)}{step.Step.Name} ({step.Duration.TotalMilliseconds:0} ms)");

            await context.Output.WriteLineAsync($"Recorded {applied.Count} step(s).");
        }

        await WriteOrphanedAsync(context.Output, await runner.FindOrphanedStreamsAsync(cancellationToken));
    }

    /// <summary>
    /// Lists the orphaned streams of a database: informational, never a failure, since their schemas and data stay on
    /// purpose until an operator drops them.
    /// </summary>
    private static async Task WriteOrphanedAsync(TextWriter output, IReadOnlyList<MigrationHistoryLocation> orphaned) {
        foreach (var location in orphaned)
            await output.WriteLineAsync(
                $"orphaned  {location}: recorded by a stream the application no longer composes; its schema and data are kept."
                + (location.Schema is null ? "" : $" Drop them with 'db drop-stream {location.Schema}'."));
    }

    /// <summary>
    /// The schema snapshot a command reads: <c>--snapshot</c>, or the content root's. A missing file at the default path
    /// means no snapshot yet; a missing file the option names is a mistake, refused before the command does anything.
    /// </summary>
    private static string ReadSnapshotPath(CommandContext context) {
        var option = context.Line.Option("snapshot");
        if (option is null) return context.DefaultSnapshotPath;
        if (!File.Exists(option))
            throw new CommandException($"--snapshot names {option}, which does not exist.", UsageError);
        return option;
    }

    private static async Task<int> StatusAsync(CommandContext context, CancellationToken cancellationToken) {
        var snapshotPath = ReadSnapshotPath(context);
        var target = CommandTarget.Read(context.Line);
        context.Line.ExpectNoOther();
        await using var provider = context.BuildProvider();
        var runner = provider.GetRequiredService<IMigrationRunner>();
        var output = context.Output;

        // The snapshot records the whole plan, both sets of steps on a host with several stores; each database is compared with
        // the tables of its own set (ADR-0166).
        var snapshot = File.Exists(snapshotPath) ? await SchemaSnapshot.ReadFileAsync(snapshotPath, cancellationToken) : null;
        IReadOnlyList<string> stale = snapshot is null
            ? []
            : [
                .. Stale(runner is OwnStoreFirstMigrationRunner stores ? stores.DescribeWholePlan() : runner.DescribePlan(), snapshot),
                .. Undescribed(provider.GetService<ISchemaStatementSource>(), snapshot)
            ];

        var problems = 0;
        var pendingAnywhere = false;
        await ForEachDatabaseAsync(context, provider, target, async database => {
            var validation = await database.Runner.ValidateAsync(cancellationToken);
            foreach (var error in validation.Errors) {
                await output.WriteLineAsync($"invalid   {StreamLabel(error.Stream)}{error.Message}");
                problems++;
            }

            foreach (var step in validation.Pending) {
                await output.WriteLineAsync($"pending   {StreamLabel(step.Stream)}{step.Name} ({step.Kind}{(step.Version is null ? "" : ", " + step.Version)})");
                problems++;
            }

            if (validation.Errors.Count == 0 && validation.Pending.Count == 0)
                await output.WriteLineAsync("The database is up to date with the migration plan.");
            else
                pendingAnywhere = true;

            await WriteOrphanedAsync(output, validation.Orphaned);

            if (snapshot is null || stale.Count > 0 || validation.Errors.Count > 0 || validation.Pending.Count > 0) return;

            var tools = database.Tools ?? throw new InvalidOperationException(
                "No database provider with the database tools is registered; call AddElarionPostgreSql or AddElarionSqlite.");
            var drift = await SchemaDrift.CheckDatabaseAsync(tools, database.Runner.DescribePlan(), snapshot,
                database.OneSetOfSteps, cancellationToken);
            foreach (var difference in drift) await output.WriteLineAsync($"drift     {difference.Message}");

            if (drift.Count == 0)
                await output.WriteLineAsync($"The database matches the schema snapshot {snapshotPath}.");
            problems += drift.Count;
        }, cancellationToken);

        if (snapshot is null) {
            await output.WriteLineAsync($"No schema snapshot at {snapshotPath}; the drift check is skipped.");
            return problems == 0 ? Success : Failure;
        }

        foreach (var message in stale) await output.WriteLineAsync($"stale     {message}");
        if (stale.Count > 0) {
            await output.WriteLineAsync($"The schema snapshot {snapshotPath} is older than the plan or the application's statements; write it again with 'db snapshot'.");
            return Failure;
        }

        // The EF Core models against the snapshot (ADR-0192): no database is asked, so it holds whatever is pending.
        problems += await CompareModelsAsync(context, provider, snapshot);

        if (pendingAnywhere)
            await output.WriteLineAsync("The database is compared with the schema snapshot once nothing is pending.");

        return problems == 0 ? Success : Failure;
    }

    private static async Task<int> SnapshotAsync(CommandContext context, CancellationToken cancellationToken) {
        var outputPath = context.Line.Option("output") ?? context.DefaultSnapshotPath;
        var database = context.Line.Option("database");
        context.Line.ExpectNoOther();

        var built = await BuildOnScratchAsync(context, database, cancellationToken);
        var snapshot = built.Snapshot;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
        await File.WriteAllTextAsync(outputPath, snapshot.ToJson(), new UTF8Encoding(false), cancellationToken);
        await context.Output.WriteLineAsync(
            $"Wrote {outputPath}: {snapshot.Tables.Count} table(s) and view(s) from {snapshot.Streams.Sum(s => s.Steps.Count)} step(s) in {snapshot.Streams.Count} stream(s), migrated on {built.DatabaseName}.");
        if (snapshot.Statements is { } statements) {
            var refused = statements.Where(s => s.Error is not null).ToList();
            await context.Output.WriteLineAsync(
                $"Described {statements.Count} statement(s){(refused.Count == 0 ? "." : $"; the database refuses {refused.Count}, which the build reports (ELSQL037):")}");
            foreach (var statement in refused)
                await context.Output.WriteLineAsync($"refused   {statement.Error!.Code} {statement.Error.Message}: {Shorten(statement.Text)}");
        }

        // The EF Core models against the schema just written (ADR-0192). The snapshot is written either way: it is the
        // database's truth, and the model is what follows it; db status fails until it does.
        await using var configured = context.BuildProvider();
        if (await CompareModelsAsync(context, configured, snapshot) > 0)
            await context.Output.WriteLineAsync(
                "An EF Core model differs from the schema the plan makes: change the model, or write a script. "
                + "db status fails until they agree.");

        return Success;
    }

    private static async Task<int> DumpAsync(CommandContext context, CancellationToken cancellationToken) {
        var streamName = context.Line.Option("stream");
        var version = context.Line.Option("version");
        var outputOption = context.Line.Option("output");
        var database = context.Line.Option("database");
        var tool = context.Line.Option("tool") is { } toolLine ? CommandLine.Split(toolLine) : null;
        var adopted = context.Line.Flag(AdoptedFlag);
        context.Line.ExpectNoOther();
        if (adopted && database is not null)
            throw new CommandException(
                $"db dump --{AdoptedFlag} needs two throwaway databases and creates them itself; it does not take --database.",
                UsageError);
        if (adopted && streamName is not null)
            throw new CommandException(
                $"db dump --{AdoptedFlag} writes the baseline script of the application's stream; it does not take --stream.",
                UsageError);

        var besides = adopted ? await DescribeStreamsBesideAsync(context, cancellationToken) : null;
        List<SchemaObjectName> adoptedTables = [];
        List<SchemaColumnName> adoptedColumns = [];
        IReadOnlyList<string> efMigrations = [];
        var request = new DumpRequest(streamName, adopted, tool, async (provider, plan, snapshot, creators) => {
            var stream = plan.FirstOrDefault(s => s.Name == streamName)
                         ?? throw new CommandException(
                             streamName is null
                                 ? "The plan has no application stream."
                                 : $"The plan has no stream named '{streamName}'; its streams are {string.Join(", ", plan.Select(s => s.Name is null ? "(application)" : "'" + s.Name + "'"))}.",
                             UsageError);
            var newest = version ?? stream.Steps.Where(s => s.Version is not null && !IsBaselineScript(s))
                .Select(s => MigrationVersion.TryParse(s.Version!, out var parsed) ? parsed : null)
                .Where(v => v is not null).Max()?.Text
                ?? throw new CommandException(
                    $"{StreamTitle(stream.Name)} has no versioned step; a baseline script stands for the steps at or below its version.",
                    Failure);
            if (!MigrationVersion.TryParse(newest, out var parsedVersion))
                throw new CommandException($"Version '{newest}' is malformed.", UsageError);

            if (besides is not null) (adoptedTables, adoptedColumns) = Adopted(snapshot, besides);
            var columns = snapshot.Tables
                .Where(t => t.Kind == SchemaTableKind.Table && creators.Tables.GetValueOrDefault(Key(t)) != stream)
                .SelectMany(t => t.Columns
                    .Where(c => creators.Columns.GetValueOrDefault(Key(t, c)) == stream)
                    .Select(c => new SchemaColumnName(new SchemaObjectName(t.Schema, t.Name), c.Name)))
                .Union(adoptedColumns)
                .ToList();
            // The runner makes the schemas of all streams before the first step, so they say nothing about a stream.
            if (stream.Name is not null && columns.Count == 0 && !creators.Tables.Values.Contains(stream)
                && !creators.Objects.Any(o => o.Value == stream && plan.All(s => s.Schema != o.Key.Name.Name)))
                throw new CommandException($"{StreamTitle(stream.Name)} created nothing; there is nothing to dump.", Failure);

            var options = new SchemaDumpOptions {
                Schema = stream.Schema,
                ExcludedSchemas = [
                    .. plan.Where(s => s.Name != stream.Name).Select(s => s.Schema).OfType<string>().Distinct(StringComparer.Ordinal)
                ],
                ExcludedTables = adoptedTables,
                AddedColumns = columns,
                ExcludedObjects = [.. creators.Objects.Where(o => o.Value != stream).Select(o => o.Key)],
                ExcludedHistories = [.. plan.Select(s => s.History)],
                Tool = tool
            };
            var script = await provider.GetRequiredService<IMigrationDatabaseTools>().DumpAsync(options, cancellationToken);
            efMigrations = EntityFrameworkMigrationsUpTo(stream, parsedVersion);
            return (NameEntityFrameworkMigrations(efMigrations) + script, parsedVersion.Text.Replace('.', '_'));
        });
        var built = await BuildOnScratchAsync(context, database, cancellationToken, request);

        var fileName = $"B{built.Dump!.Value.Version}__baseline.sql";
        var outputPath = outputOption is null
            ? Path.Combine(context.DefaultMigrationsDirectory, fileName)
            : outputOption.EndsWith(".sql", StringComparison.OrdinalIgnoreCase)
                ? outputOption
                : Path.Combine(outputOption, fileName);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
        await File.WriteAllTextAsync(outputPath, built.Dump.Value.Script, new UTF8Encoding(false), cancellationToken);
        await context.Output.WriteLineAsync(
            $"Wrote {outputPath}: the baseline script of {StreamTitle(streamName)}, dumped from {built.DatabaseName}. "
            + "Embed it like the other scripts; it runs only on a database whose history is empty.");
        if (efMigrations.Count > 0)
            await context.Output.WriteLineAsync(
                $"It names the {efMigrations.Count} EF Core migration(s) it stands for: a database that EF Core migrated to exactly "
                + "them, and that has no migration history yet, is recorded as at this version and does not run it.");
        if (adopted) await WriteAdoptedAsync(context.Output, adoptedTables, adoptedColumns);
        return Success;
    }

    private static async Task<int> ResetAsync(CommandContext context, CancellationToken cancellationToken) {
        var force = context.Line.Flag("force");
        var seed = context.Line.Flag("seed");
        var target = CommandTarget.Read(context.Line);
        context.Line.ExpectNoOther();
        if (target.Own)
            throw new CommandException(
                "db reset --own-store would forget the stores and leave them behind; reset all of them with 'db reset', or one with 'db reset --store <key>'.",
                UsageError);
        RequireDevelopment(context, "db reset drops the database", force);

        await using var provider = context.BuildProvider();
        if (target.Stores) {
            // One store, or each active one: dropped, created, migrated and seeded.
            await ForEachDatabaseAsync(context, provider, target, async database => {
                await database.Store!.ResetAsync(cancellationToken);
                await context.Output.WriteLineAsync("Dropped and created the store.");
                await MigrateAsync(context, database.Runner, cancellationToken);
                if (seed) await RunSeedsAsync(context, database, cancellationToken);
            }, cancellationToken);
            return Success;
        }

        // The host as a whole: with several stores, every one it records and then the application's own.
        if (provider.GetService<IMigrationRunner>() is OwnStoreFirstMigrationRunner stores) {
            await stores.Stores.DropStoresAsync(cancellationToken);
            await context.Output.WriteLineAsync("Dropped every store.");
        }

        await provider.GetRequiredService<IMigrationDatabaseTools>().ResetAsync(cancellationToken);
        await context.Output.WriteLineAsync("Dropped and created the database.");

        // A provider of its own: the pools of this one held connections to the database that was dropped.
        await using var migrated = context.BuildProvider();
        await MigrateAsync(context, migrated.GetRequiredService<IMigrationRunner>(), cancellationToken);
        if (seed) await RunSeedsAsync(context, CommandDatabase.Host(migrated), cancellationToken);
        return Success;
    }

    private static async Task<int> SeedAsync(CommandContext context, CancellationToken cancellationToken) {
        var force = context.Line.Flag("force");
        var target = CommandTarget.Read(context.Line);
        context.Line.ExpectNoOther();
        RequireDevelopment(context, "db seed writes development data", force);

        await using var provider = context.BuildProvider();
        if (!target.Stores) {
            // The host as a whole, or the application's own store: scopes in that one, from which a seed enters the stores it fills.
            RequireStores(context, provider, target);
            await RunSeedsAsync(context, CommandDatabase.Host(provider), cancellationToken);
            return Success;
        }

        await ForEachDatabaseAsync(context, provider, target,
            database => RunSeedsAsync(context, database, cancellationToken), cancellationToken);
        return Success;
    }

    /// <summary>
    /// Drops the schema of a stream the application no longer composes, with its tables, data and history: the
    /// deliberate step after <c>db status</c> reported it orphaned. A composed stream is refused, switched off or not,
    /// because a composed module keeps its data on purpose. On a host with several stores it visits each database the target
    /// names; one that records no history in the schema says so, and the command fails only when none did.
    /// </summary>
    private static async Task<int> DropStreamAsync(CommandContext context, CancellationToken cancellationToken) {
        // The flags first: "--force billing" reads the schema as the flag's value until the flag gives it back.
        var force = context.Line.Flag("force");
        var target = CommandTarget.Read(context.Line);
        var schema = context.Line.Argument(0)
                     ?? throw new CommandException(
                         "db drop-stream needs the schema of the stream to drop: db drop-stream <schema>.", UsageError);
        context.Line.ExpectNoOther(arguments: 1);
        RequireDevelopment(context, $"db drop-stream drops schema '{schema}' with its data", force);

        await using var provider = context.BuildProvider();
        var runner = provider.GetService<IMigrationRunner>()
                     ?? throw new InvalidOperationException("No migration plan is registered; call AddElarionMigrations.");
        var plan = runner is OwnStoreFirstMigrationRunner stores ? stores.DescribeWholePlan() : runner.DescribePlan();
        if (plan.FirstOrDefault(s => string.Equals(s.Schema, schema, StringComparison.OrdinalIgnoreCase)) is { } composed)
            throw new CommandException(
                $"The plan's {StreamTitle(composed.Name)} keeps its history in schema '{schema}': the module is composed, "
                + "and a composed module keeps its data even while it is switched off. db drop-stream drops only a stream "
                + "the application no longer composes.",
                UsageError);

        var output = context.Output;
        var dropped = 0;
        await ForEachDatabaseAsync(context, provider, target, async database => {
            var orphaned = await database.Runner.FindOrphanedStreamsAsync(cancellationToken);
            if (!orphaned.Any(l => string.Equals(l.Schema, schema, StringComparison.OrdinalIgnoreCase))) {
                await output.WriteLineAsync($"No migration history is recorded in schema '{schema}' here; nothing to drop.");
                return;
            }

            var dataDropped = await database.Runner.DropStreamAsync(schema, cancellationToken);
            dropped++;
            await output.WriteLineAsync(dataDropped
                ? $"Dropped schema '{schema}' with its tables, data and migration history."
                : $"Dropped the migration history of the stream in schema '{schema}'. This database has no schemas, so "
                  + "the stream's tables stay; drop them by hand.");
        }, cancellationToken);

        if (dropped == 0)
            throw new CommandException(
                $"db drop-stream dropped nothing: no database records a migration history in schema '{schema}'.", Failure);

        return Success;
    }

    /// <summary>Runs the seed data in scopes of <paramref name="database"/>; nothing is migrated first, so a pending step is refused.</summary>
    private static async Task RunSeedsAsync(CommandContext context, CommandDatabase database,
        CancellationToken cancellationToken) {
        if (database.RunnerOrNull is { } runner) {
            var pending = await runner.GetPendingAsync(cancellationToken);
            if (pending.Count > 0)
                throw new CommandException(
                    $"The database has {pending.Count} pending step(s) ({string.Join(", ", pending.Select(p => p.Name))}); run 'db migrate' before 'db seed'.",
                    Failure);
        }

        var seeds = await database.Services.SeedAsync(cancellationToken);
        if (seeds.Count == 0) {
            await context.Output.WriteLineAsync("No seed data is registered; register an ISeedData with AddSeedData<T>().");
            return;
        }

        foreach (var seed in seeds) await context.Output.WriteLineAsync($"seeded    {seed.Description}");
        await context.Output.WriteLineAsync($"Ran {seeds.Count} seed(s).");
    }

    /// <summary>
    /// Runs <paramref name="action"/> on each database the command's target names (ADR-0166): on a host with one
    /// database, that one; on a host with several stores, the application's own and every active one without a target, or the
    /// one the target names, each under a heading. A store's failure stops the command and names the store.
    /// </summary>
    private static async Task ForEachDatabaseAsync(CommandContext context, ServiceProvider provider, CommandTarget target,
        Func<CommandDatabase, Task> action, CancellationToken cancellationToken) {
        RequireStores(context, provider, target);
        if (provider.GetService<IStoreMigrator>() is null
            || provider.GetRequiredService<IMigrationRunner>() is not OwnStoreFirstMigrationRunner stores) {
            await action(CommandDatabase.Host(provider));
            return;
        }

        if (!target.Stores) {
            await context.Output.WriteLineAsync("The application's own store:");
            await action(new CommandDatabase(stores.Own, provider.GetService<IMigrationDatabaseTools>(), provider, null, true));
            if (target.Own) return;
        }

        IReadOnlyList<string> ids = target.Store is { } one
            ? [one]
            : await stores.Stores.ListStoresAsync(cancellationToken);
        foreach (var key in ids) {
            await context.Output.WriteLineAsync($"Store '{key}':");
            try {
                await using var store = await stores.Stores.OpenAsync(key, cancellationToken);
                await action(new CommandDatabase(store.Runner, store.Tools, store.Services, store, true));
            }
            catch (Exception ex) when (ex is MigrationException or InvalidOperationException or IOException
                                           or System.Data.Common.DbException) {
                throw new CommandException(
                    $"{context.Line.Group} {context.Line.Verb} failed on store '{key}': {ex.Message}", Failure);
            }
        }
    }

    private static void RequireStores(CommandContext context, IServiceProvider provider, CommandTarget target) {
        if (target.Any && provider.GetService<IStoreMigrator>() is null)
            throw new CommandException(
                $"{context.Line.Group} {context.Line.Verb} {target} picks one of several stores; this host keeps one database.",
                UsageError);
    }

    private static void RequireDevelopment(CommandContext context, string what, bool force) {
        if (!force && !context.Environment.IsDevelopment())
            throw new CommandException(
                $"{what}; it runs in the Development environment only, and this is '{context.Environment.EnvironmentName}'. Pass --force to run it anyway.",
                Failure);
    }

    /// <summary>
    /// <c>migration add &lt;name&gt;</c>: an empty versioned script, in the folder the stream reads its scripts from
    /// (spec 0023, FR-025), the way <c>--from-dbcontext</c> finds it.
    /// </summary>
    private static async Task<int> AddMigrationAsync(CommandContext context, CancellationToken cancellationToken) {
        var name = context.Line.Argument(0)
                   ?? throw new CommandException("migration add needs a name: migration add <name>.", UsageError);
        var streamName = context.Line.Option("stream");
        var outputOption = context.Line.Option("output");
        context.Line.ExpectNoOther(arguments: 1);

        var description = ScriptDescription(name);
        if (description.Length == 0)
            throw new CommandException($"'{name}' holds no letter or digit to name the script after.", UsageError);

        await using var provider = context.BuildProvider();
        if (streamName is not null)
            RequireStream(DescribePlanIfAny(provider), streamName);

        var sources = ScriptSourcesOf(provider, streamName);
        var directory = Path.GetFullPath(outputOption ?? DefaultScriptFolder(context, sources, streamName));
        var version = context.Time.GetUtcNow().ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        var path = Path.Combine(directory, $"V{version}__{description}.sql");
        if (File.Exists(path))
            throw new CommandException($"{path} exists already.", Failure);

        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(path, $"-- {name}\n", new UTF8Encoding(false), cancellationToken);
        await context.Output.WriteLineAsync($"Wrote {path}.");
        if (UnreadScriptWarning(context, sources, streamName, path) is { } warning)
            await context.Output.WriteLineAsync(warning);
        return Success;
    }

    /// <summary>
    /// Migrates a throwaway database with the application's plan, recording which stream created each table, and
    /// describes it; <paramref name="dump"/> writes its script from it before it is dropped.
    /// </summary>
    private static async Task<ScratchResult> BuildOnScratchAsync(CommandContext context, string? database,
        CancellationToken cancellationToken, DumpRequest? dump = null) {
        await using var configured = context.BuildProvider();
        var tools = configured.GetService<IMigrationDatabaseTools>()
                    ?? throw new CommandException(
                        "No database provider with the database tools is registered; call AddElarionPostgreSql or AddElarionSqlite.",
                        Failure);

        await using var scratch = await tools.CreateScratchDatabaseAsync(database, cancellationToken);
        await context.Output.WriteLineAsync($"Migrating {scratch.Name} with the migration plan…");
        // The whole plan on one database: a host with several stores puts itself back on one (ADR-0160).
        await using var provider = context.BuildProvider(services => {
            scratch.Redirect(services);
            OneDatabaseRegistration.ApplyAll(services);
        });
        var runner = provider.GetRequiredService<IMigrationRunner>();
        var scratchTools = provider.GetRequiredService<IMigrationDatabaseTools>();
        if (database is not null) await RefuseHistoryAsync(context, runner, scratch.Name, cancellationToken);
        var plan = runner.DescribePlan();
        var options = new SchemaDescribeOptions { ExcludedHistories = [.. plan.Select(s => s.History)] };

        // A table, a column or an entry of the dump belongs to the stream after which it first appears: the one whose steps
        // created it. What a database given with --database held before belongs to none.
        var tables = new Dictionary<(string?, string), MigrationStreamInfo?>();
        var columns = new Dictionary<(string?, string, string), MigrationStreamInfo?>();
        var objects = new Dictionary<SchemaObject, MigrationStreamInfo?>();
        if (dump is not null) await RecordAsync(null, cancellationToken);
        var framework = runner as MigrationRunner;
        if (framework is not null)
            framework.StreamCompleted = (stream, token) => RecordAsync(plan.First(s => s.Name == stream), token);

        try {
            if (dump is { Adopted: true }) {
                await RunWithoutStreamsBesideAsync(RequireFrameworkRunner(runner), cancellationToken);
            }
            else if (dump is not null && framework is not null) {
                // A stream that runs after the dumped one may change its tables, and those changes are not in its script.
                var needed = plan.TakeWhile(s => s.Name != dump.Stream).Select(s => s.Name).Append(dump.Stream).ToHashSet();
                framework.OnlyStreams = stream => needed.Contains(stream.Name);
            }

            await runner.MigrateAsync(cancellationToken);
        }
        finally {
            if (framework is not null) (framework.StreamCompleted, framework.OnlyStreams) = (null, null);
        }

        var schema = await scratchTools.DescribeAsync(options, cancellationToken);
        // The application's fixed-text statements, described on the same database (ADR-0159): a description holds only
        // against the schema it was made on, so it is written with that schema.
        var source = provider.GetService<ISchemaStatementSource>()?.Statements ?? [];
        var statements = await scratchTools.DescribeStatementsAsync(source, cancellationToken);
        var snapshot = schema with {
            Statements = statements?.OrderBy(s => s.Text, StringComparer.Ordinal).ToList(),
            Streams = [
                .. plan.Select(stream => new SchemaSnapshotStream {
                    Name = stream.Name,
                    Schema = stream.Schema,
                    HistoryTable = stream.History.TableName,
                    Steps = [.. stream.Steps.Select(step => new SchemaSnapshotStep(step.Kind, step.Version, step.Name, step.Checksum))]
                })
            ],
            Tables = [.. schema.Tables.Select(table => table with { Stream = tables.GetValueOrDefault(Key(table))?.Name })]
        };

        (string Script, string Version)? dumped = dump is null
            ? null
            : await dump.WriteAsync(provider, plan, snapshot, new Creators(tables, columns, objects));
        return new ScratchResult(snapshot, scratch.Name, dumped);

        async Task RecordAsync(MigrationStreamInfo? creator, CancellationToken token) {
            foreach (var table in (await scratchTools.DescribeAsync(options, token)).Tables) {
                tables.TryAdd(Key(table), creator);
                foreach (var column in table.Columns) columns.TryAdd(Key(table, column), creator);
            }

            // Only a dump needs them; the snapshot describes tables and views.
            if (dump is null) return;
            var entries = new SchemaDumpOptions { ExcludedHistories = options.ExcludedHistories, Tool = dump.Tool };
            foreach (var created in await scratchTools.DescribeObjectsAsync(entries, token))
                objects.TryAdd(created, creator);
        }
    }

    private static (string?, string) Key(SchemaTable table) {
        return (table.Schema?.ToLowerInvariant(), table.Name.ToLowerInvariant());
    }

    private static (string?, string, string) Key(SchemaTable table, SchemaColumn column) {
        return (table.Schema?.ToLowerInvariant(), table.Name.ToLowerInvariant(), column.Name.ToLowerInvariant());
    }

    /// <summary>
    /// The baseline script <c>db dump</c> asks <see cref="BuildOnScratchAsync"/> for. With <paramref name="Adopted"/> the
    /// application's own steps run first, without the streams beside them, and own what they create.
    /// </summary>
    /// <param name="Stream">The stream to dump; <see langword="null"/> for the application's.</param>
    /// <param name="Adopted">Whether a store took tables over from the application's steps.</param>
    /// <param name="Tool">The dump tool's command line, or <see langword="null"/>.</param>
    /// <param name="WriteAsync">Writes the script from the migrated database.</param>
    private sealed record DumpRequest(string? Stream, bool Adopted, IReadOnlyList<string>? Tool,
        Func<IServiceProvider, IReadOnlyList<MigrationStreamInfo>, SchemaSnapshot, Creators,
            Task<(string Script, string Version)>> WriteAsync);

    /// <summary>
    /// The stream that created each table, each column and each entry of the dump; <see langword="null"/> for what the
    /// database held before the plan ran.
    /// </summary>
    private sealed record Creators(IReadOnlyDictionary<(string?, string), MigrationStreamInfo?> Tables,
        IReadOnlyDictionary<(string?, string, string), MigrationStreamInfo?> Columns,
        IReadOnlyDictionary<SchemaObject, MigrationStreamInfo?> Objects);

    /// <summary>
    /// The plan's steps a snapshot does not record with the same kind, name and checksum: the steps added or changed
    /// since the snapshot was written.
    /// </summary>
    internal static IReadOnlyList<string> Stale(IReadOnlyList<MigrationStreamInfo> plan, SchemaSnapshot snapshot) {
        var messages = new List<string>();
        foreach (var stream in plan) {
            var recorded = snapshot.Streams.FirstOrDefault(s => s.Name == stream.Name);
            foreach (var step in stream.Steps) {
                var match = recorded?.Steps.FirstOrDefault(s => s.Kind == step.Kind && s.Name == step.Name);
                if (match is null)
                    messages.Add($"{StreamLabel(stream.Name)}{step.Name} is not in the schema snapshot.");
                else if (match.Checksum != step.Checksum)
                    messages.Add($"{StreamLabel(stream.Name)}{step.Name} changed since the schema snapshot was written.");
            }
        }

        return messages;
    }

    /// <summary>
    /// The application's fixed-text statements a snapshot that describes statements does not hold: added or changed since
    /// it was written (ADR-0159). A snapshot of a provider that describes none is not asked.
    /// </summary>
    internal static IReadOnlyList<string> Undescribed(ISchemaStatementSource? source, SchemaSnapshot snapshot) {
        if (source is null || snapshot.Statements is not { } described) return [];

        var texts = described.Select(s => s.Text).ToHashSet(StringComparer.Ordinal);
        return [
            .. source.Statements
                .Where(text => !texts.Contains(text))
                .Order(StringComparer.Ordinal)
                .Select(text => $"statement not described: {Shorten(text)}")
        ];
    }

    /// <summary>A statement's text on one line, cut after 100 characters, for a message.</summary>
    private static string Shorten(string text) {
        var line = string.Join(' ', text.Split((char[]) ['\r', '\n', '\t', ' '], StringSplitOptions.RemoveEmptyEntries));
        return line.Length <= 100 ? line : line[..99] + "…";
    }

    private static bool IsBaselineScript(MigrationStepInfo step) {
        return step.Kind == MigrationStepKinds.Sql && step.Name.StartsWith('B');
    }

    /// <summary>A script description from a name: <c>AddStatusToOrders</c> and <c>add status to orders</c> both give <c>add_status_to_orders</c>.</summary>
    internal static string ScriptDescription(string name) {
        var builder = new StringBuilder();
        for (var i = 0; i < name.Length; i++) {
            var c = name[i];
            if (char.IsAsciiLetterOrDigit(c)) {
                var boundary = char.IsUpper(c) && i > 0 && (char.IsLower(name[i - 1]) || char.IsDigit(name[i - 1])
                                                            || (i + 1 < name.Length && char.IsLower(name[i + 1]) && char.IsUpper(name[i - 1])));
                if (boundary && builder.Length > 0 && builder[^1] != '_') builder.Append('_');
                builder.Append(char.ToLowerInvariant(c));
            }
            else if (builder.Length > 0 && builder[^1] != '_') {
                builder.Append('_');
            }
        }

        return builder.ToString().Trim('_');
    }

    private static string Outcome(MigrationOutcome outcome) {
        return outcome switch {
            MigrationOutcome.Applied => "applied",
            MigrationOutcome.Satisfied => "satisfied",
            MigrationOutcome.Baseline => "baseline",
            _ => "failed"
        };
    }

    private static string StreamLabel(string? stream) => stream is null ? "" : $"[{stream}] ";

    private static string StreamTitle(string? stream) => stream is null ? "the application's stream" : $"stream '{stream}'";

    private sealed record ScratchResult(SchemaSnapshot Snapshot, string DatabaseName, (string Script, string Version)? Dump);

    /// <summary>
    /// Which of a host's stores a command acts on (ADR-0166): <c>--store &lt;key&gt;</c>,
    /// <c>--all-stores</c> (every active one) or <c>--own-store</c>, one at a time; none is the host as a whole.
    /// </summary>
    private sealed record CommandTarget(string? Store, bool AllStores, bool Own) {
        /// <summary>Whether a target was given at all.</summary>
        public bool Any => Store is not null || AllStores || Own;

        /// <summary>Whether the target is other stores than the application's own: one, or every active one.</summary>
        public bool Stores => Store is not null || AllStores;

        public static CommandTarget Read(CommandLine line) {
            var target = new CommandTarget(line.Option("store"), line.Flag("all-stores"), line.Flag("own-store"));
            if ((target.Store is null ? 0 : 1) + (target.AllStores ? 1 : 0) + (target.Own ? 1 : 0) > 1)
                throw new CommandException(
                    $"{line.Group} {line.Verb} takes one of --store, --all-stores and --own-store.", UsageError);
            return target;
        }

        public override string ToString() {
            return Store is { } store ? $"--store {store}" : AllStores ? "--all-stores" : Own ? "--own-store" : "";
        }
    }

    /// <summary>
    /// One database a command acts on: its runner, its tools, the services whose scopes reach it, and the opened store
    /// when it is one. <paramref name="OneSetOfSteps"/> marks one of several stores, which hold one set.
    /// </summary>
    private sealed record CommandDatabase(
        IMigrationRunner? RunnerOrNull,
        IMigrationDatabaseTools? Tools,
        IServiceProvider Services,
        StoreTarget? Store,
        bool OneSetOfSteps) {
        public IMigrationRunner Runner => RunnerOrNull
                                          ?? throw new InvalidOperationException(
                                              "No migration plan is registered; call AddElarionMigrations.");

        /// <summary>The host as a whole: its runner, its tools, its services.</summary>
        public static CommandDatabase Host(IServiceProvider provider) {
            return new CommandDatabase(provider.GetService<IMigrationRunner>(),
                provider.GetService<IMigrationDatabaseTools>(), provider, null, false);
        }
    }

    private sealed record CommandContext(
        IServiceCollection Services,
        IHostEnvironment Environment,
        CommandLine Line,
        TextWriter Output,
        TimeProvider Time) {
        public string DefaultSnapshotPath => Path.Combine(Environment.ContentRootPath, SchemaSnapshot.FileName);

        public string DefaultMigrationsDirectory => Path.Combine(Environment.ContentRootPath, "Migrations");

        /// <summary>
        /// A provider over a copy of the application's registrations, changed by <paramref name="change"/>, that says it
        /// runs a database command and does not serve (<see cref="DatabaseCommandServices"/>).
        /// </summary>
        public ServiceProvider BuildProvider(Action<IServiceCollection>? change = null) {
            return BuildCommandProvider(Services, change);
        }
    }

    /// <summary>
    /// The services a database command runs with: a copy of <paramref name="services"/>, the application's registrations,
    /// that says it runs a database command and does not serve (<see cref="DatabaseCommandServices"/>), changed by
    /// <paramref name="change"/>.
    /// </summary>
    internal static ServiceProvider BuildCommandProvider(IServiceCollection services,
        Action<IServiceCollection>? change = null) {
        IServiceCollection copy = new ServiceCollection();
        foreach (var descriptor in services) copy.Add(descriptor);
        copy.AddSingleton(DatabaseCommandServices.Instance);

        change?.Invoke(copy);
        return copy.BuildServiceProvider();
    }
}
