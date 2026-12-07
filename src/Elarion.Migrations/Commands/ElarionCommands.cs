using System.Globalization;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Elarion.Migrations;

/// <summary>
/// The database commands (ADR-0150). Each builds a service provider of its own from the application's registrations;
/// <c>db snapshot</c> and <c>db dump</c> build a second one whose database registrations point at a throwaway
/// database, so that the whole plan, its code and EF Core steps included, runs there and nowhere else.
/// </summary>
internal static class ElarionCommands {
    public const int Success = 0;
    public const int Failure = 1;
    public const int UsageError = 2;

    private const string Usage =
        """
        Elarion commands (dotnet run -- <command>):
          db migrate                     apply every pending step of the migration plan
          db status [--snapshot <file>]  list pending steps and problems; compare the schema snapshot with the
                                         plan and the database; exit 1 when anything is pending, stale or drifted
          db snapshot [--output <file>] [--database <connection string>]
                                         migrate a throwaway database with the plan and write the schema
                                         snapshot (elarion-sql-schema.json) from it, with the application's
                                         fixed-text statements described on it (PostgreSQL)
          db dump [--stream <name>] [--version <v>] [--output <dir or file>] [--database <connection string>]
                  [--tool "<dump tool command line>"]
                                         migrate a throwaway database and write a baseline script of one stream
          db reset [--seed] [--force]    drop and recreate the configured database, migrate it, and with --seed
                                         load the seed data (Development only, unless --force)
          db seed [--force]              load the seed data (ISeedData) into the configured database
                                         (Development only, unless --force)
          migration add <name> [--output <dir>]
                                         write an empty versioned script V{timestamp}__{name}.sql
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
                ("migration", "add") => await AddMigrationAsync(context),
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
        context.Line.ExpectNoOther();
        await using var provider = context.BuildProvider();
        var applied = await provider.GetRequiredService<IMigrationRunner>().MigrateAsync(cancellationToken);
        if (applied.Count == 0) {
            await context.Output.WriteLineAsync("The database is up to date; nothing to apply.");
            return Success;
        }

        foreach (var step in applied)
            await context.Output.WriteLineAsync(
                $"{Outcome(step.Outcome),-9} {StreamLabel(step.Step.Stream)}{step.Step.Name} ({step.Duration.TotalMilliseconds:0} ms)");

        await context.Output.WriteLineAsync($"Recorded {applied.Count} step(s).");
        return Success;
    }

    private static async Task<int> StatusAsync(CommandContext context, CancellationToken cancellationToken) {
        var snapshotPath = context.Line.Option("snapshot") ?? context.DefaultSnapshotPath;
        context.Line.ExpectNoOther();
        await using var provider = context.BuildProvider();
        var runner = provider.GetRequiredService<IMigrationRunner>();
        var output = context.Output;
        var problems = 0;

        var validation = await runner.ValidateAsync(cancellationToken);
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

        if (!File.Exists(snapshotPath)) {
            await output.WriteLineAsync($"No schema snapshot at {snapshotPath}; the drift check is skipped.");
            return problems == 0 ? Success : Failure;
        }

        var snapshot = await SchemaSnapshot.ReadFileAsync(snapshotPath, cancellationToken);
        var stale = Stale(runner.DescribePlan(), snapshot);
        stale = [.. stale, .. Undescribed(provider.GetService<ISchemaStatementSource>(), snapshot)];
        foreach (var message in stale) await output.WriteLineAsync($"stale     {message}");

        if (stale.Count > 0) {
            await output.WriteLineAsync($"The schema snapshot {snapshotPath} is older than the plan or the application's statements; write it again with 'db snapshot'.");
            return Failure;
        }

        if (validation.Pending.Count > 0 || validation.Errors.Count > 0) {
            await output.WriteLineAsync("The database is compared with the schema snapshot once nothing is pending.");
            return Failure;
        }

        var drift = await SchemaDrift.CheckAsync(provider, snapshot, cancellationToken);
        foreach (var difference in drift) await output.WriteLineAsync($"drift     {difference.Message}");

        if (drift.Count == 0)
            await output.WriteLineAsync($"The database matches the schema snapshot {snapshotPath}.");

        return problems + drift.Count == 0 ? Success : Failure;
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

        return Success;
    }

    private static async Task<int> DumpAsync(CommandContext context, CancellationToken cancellationToken) {
        var streamName = context.Line.Option("stream");
        var version = context.Line.Option("version");
        var outputOption = context.Line.Option("output");
        var database = context.Line.Option("database");
        var tool = context.Line.Option("tool") is { } toolLine ? CommandLine.Split(toolLine) : null;
        context.Line.ExpectNoOther();

        var built = await BuildOnScratchAsync(context, database, cancellationToken, async (provider, plan, snapshot) => {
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

            var others = plan.Where(s => s.Name != stream.Name).ToList();
            var options = new SchemaDumpOptions {
                Schema = stream.Schema,
                Tables = stream.Schema is null && stream.Name is not null
                    ? [.. snapshot.Tables.Where(t => t.Stream == stream.Name).Select(t => new SchemaObjectName(t.Schema, t.Name))]
                    : null,
                ExcludedSchemas = stream.Schema is null
                    ? [.. others.Select(s => s.Schema).OfType<string>().Distinct(StringComparer.Ordinal)]
                    : [],
                ExcludedTables = [
                    .. snapshot.Tables
                        .Where(t => t.Stream != stream.Name && !others.Any(o => o.Schema is not null && SchemaNames.Same(o.Schema, t.Schema)))
                        .Select(t => new SchemaObjectName(t.Schema, t.Name))
                ],
                ExcludedHistories = [.. plan.Select(s => s.History)],
                Tool = tool
            };
            var script = await provider.GetRequiredService<IMigrationDatabaseTools>().DumpAsync(options, cancellationToken);
            return (script, parsedVersion.Text.Replace('.', '_'));
        });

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
        return Success;
    }

    private static async Task<int> ResetAsync(CommandContext context, CancellationToken cancellationToken) {
        var force = context.Line.Flag("force");
        var seed = context.Line.Flag("seed");
        context.Line.ExpectNoOther();
        RequireDevelopment(context, "db reset drops the database", force);

        await using (var provider = context.BuildProvider())
            await provider.GetRequiredService<IMigrationDatabaseTools>().ResetAsync(cancellationToken);

        await context.Output.WriteLineAsync("Dropped and created the database.");
        var migrated = await MigrateAsync(context, cancellationToken);
        return migrated != Success || !seed ? migrated : await RunSeedsAsync(context, cancellationToken);
    }

    private static async Task<int> SeedAsync(CommandContext context, CancellationToken cancellationToken) {
        var force = context.Line.Flag("force");
        context.Line.ExpectNoOther();
        RequireDevelopment(context, "db seed writes development data", force);
        return await RunSeedsAsync(context, cancellationToken);
    }

    /// <summary>Runs the seed data in a provider of its own; nothing is migrated first, so a pending step is refused.</summary>
    private static async Task<int> RunSeedsAsync(CommandContext context, CancellationToken cancellationToken) {
        await using var provider = context.BuildProvider();
        if (provider.GetService<IMigrationRunner>() is { } runner) {
            var pending = await runner.GetPendingAsync(cancellationToken);
            if (pending.Count > 0)
                throw new CommandException(
                    $"The database has {pending.Count} pending step(s) ({string.Join(", ", pending.Select(p => p.Name))}); run 'db migrate' before 'db seed'.",
                    Failure);
        }

        var seeds = await provider.SeedAsync(cancellationToken);
        if (seeds.Count == 0) {
            await context.Output.WriteLineAsync("No seed data is registered; register an ISeedData with AddSeedData<T>().");
            return Success;
        }

        foreach (var seed in seeds) await context.Output.WriteLineAsync($"seeded    {seed.Description}");
        await context.Output.WriteLineAsync($"Ran {seeds.Count} seed(s).");
        return Success;
    }

    private static void RequireDevelopment(CommandContext context, string what, bool force) {
        if (!force && !context.Environment.IsDevelopment())
            throw new CommandException(
                $"{what}; it runs in the Development environment only, and this is '{context.Environment.EnvironmentName}'. Pass --force to run it anyway.",
                Failure);
    }

    private static async Task<int> AddMigrationAsync(CommandContext context) {
        var name = context.Line.Argument(0)
                   ?? throw new CommandException("migration add needs a name: migration add <name>.", UsageError);
        var directory = context.Line.Option("output") ?? context.DefaultMigrationsDirectory;
        context.Line.ExpectNoOther(arguments: 1);

        var description = ScriptDescription(name);
        if (description.Length == 0)
            throw new CommandException($"'{name}' holds no letter or digit to name the script after.", UsageError);

        var version = context.Time.GetUtcNow().ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"V{version}__{description}.sql");
        if (File.Exists(path))
            throw new CommandException($"{path} exists already.", Failure);

        await File.WriteAllTextAsync(path, $"-- {name}\n", new UTF8Encoding(false));
        await context.Output.WriteLineAsync($"Wrote {path}.");
        return Success;
    }

    /// <summary>
    /// Migrates a throwaway database with the application's plan, recording which stream created each table, and
    /// describes it; <paramref name="dump"/> runs on it before it is dropped.
    /// </summary>
    private static async Task<ScratchResult> BuildOnScratchAsync(CommandContext context, string? database,
        CancellationToken cancellationToken,
        Func<IServiceProvider, IReadOnlyList<MigrationStreamInfo>, SchemaSnapshot, Task<(string Script, string Version)>>? dump = null) {
        await using var configured = context.BuildProvider();
        var tools = configured.GetService<IMigrationDatabaseTools>()
                    ?? throw new CommandException(
                        "No database provider with the database tools is registered; call AddElarionPostgreSql or AddElarionSqlite.",
                        Failure);

        await using var scratch = await tools.CreateScratchDatabaseAsync(database, cancellationToken);
        await context.Output.WriteLineAsync($"Migrating {scratch.Name} with the migration plan…");
        // The whole plan on one database: a host with a store per tenant puts itself back on one (ADR-0160).
        await using var provider = context.BuildProvider(services => {
            scratch.Redirect(services);
            OneDatabaseRegistration.ApplyAll(services);
        });
        var runner = provider.GetRequiredService<IMigrationRunner>();
        var scratchTools = provider.GetRequiredService<IMigrationDatabaseTools>();
        var plan = runner.DescribePlan();
        var options = new SchemaDescribeOptions { ExcludedHistories = [.. plan.Select(s => s.History)] };

        // A table belongs to the stream after which it first appears: the stream whose steps created it.
        var owners = new Dictionary<(string?, string), string?>();
        if (runner is MigrationRunner framework)
            framework.StreamCompleted = async (stream, token) => {
                var described = await scratchTools.DescribeAsync(options, token);
                foreach (var table in described.Tables)
                    owners.TryAdd(Key(table), stream);
            };

        try {
            await runner.MigrateAsync(cancellationToken);
        }
        finally {
            if (runner is MigrationRunner framework1) framework1.StreamCompleted = null;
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
            Tables = [.. schema.Tables.Select(table => table with { Stream = owners.GetValueOrDefault(Key(table)) })]
        };

        (string Script, string Version)? dumped = dump is null ? null : await dump(provider, plan, snapshot);
        return new ScratchResult(snapshot, scratch.Name, dumped);

        static (string?, string) Key(SchemaTable table) {
            return (table.Schema?.ToLowerInvariant(), table.Name.ToLowerInvariant());
        }
    }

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

    private sealed record CommandContext(
        IServiceCollection Services,
        IHostEnvironment Environment,
        CommandLine Line,
        TextWriter Output,
        TimeProvider Time) {
        public string DefaultSnapshotPath => Path.Combine(Environment.ContentRootPath, SchemaSnapshot.FileName);

        public string DefaultMigrationsDirectory => Path.Combine(Environment.ContentRootPath, "Migrations");

        /// <summary>A provider over a copy of the application's registrations, changed by <paramref name="change"/>.</summary>
        public ServiceProvider BuildProvider(Action<IServiceCollection>? change = null) {
            IServiceCollection copy = new ServiceCollection();
            foreach (var descriptor in Services) copy.Add(descriptor);

            change?.Invoke(copy);
            return copy.BuildServiceProvider();
        }
    }
}

/// <summary>A command that cannot go on, with the message to print and the exit code.</summary>
internal sealed class CommandException(string message, int exitCode) : Exception(message) {
    public int ExitCode { get; } = exitCode;
}

/// <summary>The arguments of a command: <c>group verb [arguments] [--option value | --option=value | --flag]</c>.</summary>
internal sealed class CommandLine {
    private readonly List<string> _arguments = [];
    private readonly Dictionary<string, string?> _options = new(StringComparer.Ordinal);
    private readonly HashSet<string> _read = new(StringComparer.Ordinal);
    private int _argumentsRead;

    private CommandLine(string group, string verb) {
        Group = group;
        Verb = verb;
    }

    public string Group { get; }

    public string Verb { get; }

    public static CommandLine Parse(IReadOnlyList<string> args) {
        var line = new CommandLine(args[0], args.Count > 1 ? args[1] : "help");
        for (var i = 2; i < args.Count; i++) {
            var arg = args[i];
            if (!arg.StartsWith("--", StringComparison.Ordinal)) {
                line._arguments.Add(arg);
                continue;
            }

            var equals = arg.IndexOf('=', StringComparison.Ordinal);
            if (equals > 2) {
                line._options[arg[2..equals]] = arg[(equals + 1)..];
                continue;
            }

            var name = arg[2..];
            if (i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                line._options[name] = args[++i];
            else
                line._options[name] = null;
        }

        return line;
    }

    public string? Option(string name) {
        _read.Add(name);
        if (!_options.TryGetValue(name, out var value)) return null;

        return value ?? throw new CommandException($"--{name} needs a value.", ElarionCommands.UsageError);
    }

    public bool Flag(string name) {
        _read.Add(name);
        if (!_options.TryGetValue(name, out var value)) return false;

        // "--force value" read the next word as the flag's value; it is an argument after all.
        if (value is not null) _arguments.Add(value);
        return true;
    }

    public string? Argument(int index) {
        _argumentsRead = Math.Max(_argumentsRead, index + 1);
        return index < _arguments.Count ? _arguments[index] : null;
    }

    /// <summary>Refuses an option or argument the command did not read.</summary>
    public void ExpectNoOther(int arguments = 0) {
        var unknown = _options.Keys.Where(name => !_read.Contains(name)).ToList();
        if (unknown.Count > 0)
            throw new CommandException(
                $"{Group} {Verb} does not take {string.Join(", ", unknown.Select(n => "--" + n))}.", ElarionCommands.UsageError);

        if (_arguments.Count > Math.Max(arguments, _argumentsRead))
            throw new CommandException(
                $"{Group} {Verb} does not take '{string.Join(' ', _arguments.Skip(arguments))}'.", ElarionCommands.UsageError);
    }

    /// <summary>A command line into words: spaces separate, double quotes group.</summary>
    public static IReadOnlyList<string> Split(string commandLine) {
        var words = new List<string>();
        var current = new StringBuilder();
        var quoted = false;
        var any = false;
        foreach (var c in commandLine) {
            if (c == '"') {
                quoted = !quoted;
                any = true;
                continue;
            }

            if (char.IsWhiteSpace(c) && !quoted) {
                if (any) words.Add(current.ToString());
                current.Clear();
                any = false;
                continue;
            }

            current.Append(c);
            any = true;
        }

        if (any) words.Add(current.ToString());
        return words;
    }
}
