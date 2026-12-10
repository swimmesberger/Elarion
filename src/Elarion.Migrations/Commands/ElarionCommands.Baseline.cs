using System.Globalization;
using System.Text;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Migrations;

/// <summary>
/// The way from a schema that EF Core's <c>EnsureCreated</c> made to a migration stream (ADR-0188):
/// <c>migration add &lt;name&gt; --from-dbcontext &lt;context&gt;</c> writes the context's create script as the
/// stream's first script, and <c>db baseline &lt;version&gt;</c> marks a database whose tables exist already as being
/// at that version, so the script never runs there.
/// </summary>
internal static partial class ElarionCommands {
    private const string FromDbContextOption = "from-dbcontext";
    private const string PartialFlag = "partial";

    private static async Task<int> AddMigrationFromModelAsync(CommandContext context, CancellationToken cancellationToken) {
        var name = context.Line.Argument(0)
                   ?? throw new CommandException(
                       "migration add needs a name: migration add <name> --from-dbcontext <context>.", UsageError);
        var modelName = context.Line.Option(FromDbContextOption)!;
        var streamName = context.Line.Option("stream");
        var kindOption = context.Line.Option("kind") ?? "V";
        var outputOption = context.Line.Option("output");
        var snapshotPath = context.Line.Option("snapshot") ?? context.DefaultSnapshotPath;
        var partial = context.Line.Flag(PartialFlag);
        context.Line.ExpectNoOther(arguments: 1);

        var kind = kindOption.ToUpperInvariant() switch {
            "V" => 'V',
            "B" => 'B',
            _ => throw new CommandException(
                $"--kind takes V (a versioned script, the default) or B (a baseline script), not '{kindOption}'.",
                UsageError)
        };
        var description = ScriptDescription(name);
        if (description.Length == 0)
            throw new CommandException($"'{name}' holds no letter or digit to name the script after.", UsageError);

        await using var provider = context.BuildProvider();
        var generators = provider.GetServices<IModelScriptGenerator>().ToList();
        if (generators.Count == 0)
            throw new CommandException(
                "migration add --from-dbcontext needs the generator of EF Core create scripts: reference "
                + "Elarion.Migrations.EntityFrameworkCore, which builder.AddElarion(…) then registers (or call "
                + "services.AddEntityFrameworkCreateScripts()).",
                Failure);

        var models = context.Services
            .Where(d => !d.IsKeyedService && generators.Any(g => g.CanGenerate(d.ServiceType)))
            .Select(d => d.ServiceType)
            .Distinct()
            .ToList();
        var matches = models
            .Where(t => string.Equals(t.Name, modelName, StringComparison.Ordinal)
                        || string.Equals(t.FullName, modelName, StringComparison.Ordinal))
            .ToList();
        if (matches.Count != 1)
            throw new CommandException(
                (matches.Count == 0
                    ? $"The application registers no EF Core context named '{modelName}'"
                    : $"'{modelName}' names several contexts; give the full name")
                + (models.Count == 0
                    ? "; it registers none."
                    : $"; its contexts are {string.Join(", ", models.Select(t => t.FullName).Order(StringComparer.Ordinal))}."),
                UsageError);
        var modelType = matches[0];

        // The stream the script belongs to. A versioned script that creates the whole schema is a stream's first step:
        // on a stream with versioned steps it would create what they created.
        if (RequireStream(DescribePlanIfAny(provider), streamName) is { } stream) {
            var versioned = stream.Steps.Where(s => s.Version is not null && !IsBaselineScript(s)).ToList();
            if (kind == 'V' && versioned.Count > 0)
                throw new CommandException(
                    $"{char.ToUpperInvariant(StreamTitle(streamName)[0])}{StreamTitle(streamName)[1..]} has versioned steps "
                    + $"already ({string.Join(", ", versioned.Select(s => s.Name))}), and a script that creates the whole "
                    + "schema would create what they created. Write it with --kind B, as a baseline script that stands "
                    + "for them on a new database, or write the change as a script of its own.",
                    Failure);
        }

        // Where the stream reads its scripts from (the embedded scripts of its sources, possibly of another assembly):
        // the default folder is theirs, and a file the stream would not read is written with a warning that says why.
        var sources = ScriptSourcesOf(provider, streamName);
        var directory = Path.GetFullPath(outputOption ?? DefaultScriptFolder(context, sources, streamName));
        if (Directory.Exists(directory)
            && Directory.EnumerateFiles(directory, $"*__{description}.sql").FirstOrDefault() is { } existing)
            throw new CommandException(
                $"{existing} exists already; a create script is written once. Delete it to write it again.", Failure);

        ModelCreateScript created;
        var scope = provider.CreateAsyncScope();
        await using (scope.ConfigureAwait(false)) {
            var model = scope.ServiceProvider.GetRequiredService(modelType);
            created = generators.First(g => g.CanGenerate(modelType)).GenerateCreateScript(model);
        }

        var script = created.Script;

        // The script stands for the stream on a new database, so it must create what the snapshot records for the
        // stream. A context that no longer maps the tables moved to the SQL tier writes a script without them.
        string? coverageWarning = null;
        var coverage = await CheckCoverageAsync(snapshotPath, created, streamName, cancellationToken);
        if (coverage.Missing.Count > 0) {
            var lacks = $"lacks {coverage.Missing.Count} of the {coverage.Expected} table(s) and view(s) the schema snapshot "
                        + $"{snapshotPath} records for {StreamTitle(streamName)}: {string.Join(", ", coverage.Missing)}";
            if (!partial)
                throw new CommandException(
                    $"The create script of {modelType.FullName} {lacks}. A new database built from it would lack them "
                    + "and the foreign keys that reference them. Map them in the context and run the command again, or pass "
                    + $"--{PartialFlag} to write the script anyway and add their statements to it by hand before a "
                    + "database runs it.",
                    UsageError);
            coverageWarning = $"warning: the script {lacks}. Add their statements, and the foreign keys that reference them, "
                              + "to it by hand before a database runs it.";
        }

        var version = context.Time.GetUtcNow().ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        var path = Path.Combine(directory, $"{kind}{version}__{description}.sql");
        if (File.Exists(path))
            throw new CommandException($"{path} exists already.", Failure);

        Directory.CreateDirectory(directory);
        var text = new StringBuilder()
            .Append("-- ").Append(name).Append(": the schema of ").Append(modelType.FullName)
            .Append(", written by 'migration add --from-dbcontext'.\n\n")
            .Append(script.Replace("\r\n", "\n", StringComparison.Ordinal).Trim('\n'))
            .Append('\n')
            .ToString();
        await File.WriteAllTextAsync(path, text, new UTF8Encoding(false), cancellationToken);

        var streamArgument = streamName is null ? "" : $" --stream {streamName}";
        await context.Output.WriteLineAsync(
            $"Wrote {path}: the schema of {modelType.FullName}, as {(kind == 'V' ? "the first versioned script" : "a baseline script")} "
            + $"of {StreamTitle(streamName)}. A database whose tables exist already runs "
            + $"'db baseline {version}{streamArgument}' once, before it migrates.");
        if (coverage.Unchecked is { } uncheckedLine)
            await context.Output.WriteLineAsync(uncheckedLine);
        if (coverageWarning is not null)
            await context.Output.WriteLineAsync(coverageWarning);
        if (UnreadScriptWarning(context, sources, streamName, path) is { } warning)
            await context.Output.WriteLineAsync(warning);
        return Success;
    }

    /// <summary>
    /// The tables and views the schema snapshot at <paramref name="snapshotPath"/> records for the stream that
    /// <paramref name="created"/> does not create. Only the stream's own objects count: history tables are never in a
    /// snapshot, and the framework's stores keep their tables in streams of their own. Without a snapshot, or one that
    /// does not record the stream, nothing is missing and <see cref="ScriptCoverage.Unchecked"/> says why.
    /// </summary>
    private static async Task<ScriptCoverage> CheckCoverageAsync(string snapshotPath, ModelCreateScript created,
        string? streamName, CancellationToken cancellationToken) {
        if (!File.Exists(snapshotPath))
            return new ScriptCoverage([], 0, $"No schema snapshot at {snapshotPath}; the script is not checked against one.");

        var snapshot = await SchemaSnapshot.ReadFileAsync(snapshotPath, cancellationToken);
        if (snapshot.Streams.Count > 0 && snapshot.Streams.All(s => s.Name != streamName))
            return new ScriptCoverage([], 0,
                $"The schema snapshot {snapshotPath} does not record {StreamTitle(streamName)}; the script is not checked against it.");

        var expected = snapshot.Tables.Where(t => t.Stream == streamName).ToList();
        var missing = expected
            .Where(t => !created.Tables.Any(c => SchemaNames.Same(c.Schema ?? snapshot.DefaultSchema, t.Schema)
                                                 && SchemaNames.Same(c.Name, t.Name)))
            .Select(t => t.Kind == SchemaTableKind.View ? t.QualifiedName + " (view)" : t.QualifiedName)
            .ToList();
        return new ScriptCoverage(missing, expected.Count, null);
    }

    /// <param name="Missing">The snapshot's tables and views of the stream the script does not create.</param>
    /// <param name="Expected">How many tables and views the snapshot records for the stream.</param>
    /// <param name="Unchecked">Why the script was not checked; <see langword="null"/> when it was.</param>
    private sealed record ScriptCoverage(IReadOnlyList<string> Missing, int Expected, string? Unchecked);

    /// <summary>
    /// The stream of <paramref name="plan"/> named <paramref name="streamName"/> (the application's for
    /// <see langword="null"/>); <see langword="null"/> without a plan, where only the application's stream can be named.
    /// </summary>
    /// <exception cref="CommandException">The plan has no such stream: exit code 2.</exception>
    private static MigrationStreamInfo? RequireStream(IReadOnlyList<MigrationStreamInfo>? plan, string? streamName) {
        if (plan is null)
            return streamName is null
                ? null
                : throw new CommandException(
                    $"The plan has no stream named '{streamName}': it has no step and no stream yet.", UsageError);

        return plan.FirstOrDefault(s => s.Name == streamName)
               ?? throw new CommandException(
                   $"The plan has no stream named '{streamName}'; its streams are "
                   + $"{string.Join(", ", plan.Select(s => s.Name is null ? "(application)" : "'" + s.Name + "'"))}.",
                   UsageError);
    }

    /// <summary>
    /// The plan, or <see langword="null"/> when none is registered or no runner can be built yet: an application that
    /// writes its first script may have no step source, which a runner refuses.
    /// </summary>
    private static IReadOnlyList<MigrationStreamInfo>? DescribePlanIfAny(IServiceProvider provider) {
        IMigrationRunner? runner;
        try {
            runner = provider.GetService<IMigrationRunner>();
        }
        catch (InvalidOperationException) {
            // A runner without a step source refuses to be built; the plan then has no step a create script could
            // collide with.
            return null;
        }

        return runner switch {
            null => null,
            CatalogFirstMigrationRunner tenants => tenants.DescribeWholePlan(),
            _ => runner.DescribePlan()
        };
    }

    private static async Task<int> BaselineAsync(CommandContext context, CancellationToken cancellationToken) {
        var target = CommandTarget.Read(context.Line);
        var streamName = context.Line.Option("stream");
        var description = context.Line.Option("description");
        var version = context.Line.Argument(0)
                      ?? throw new CommandException(
                          "db baseline needs the version the existing schema is at: db baseline <version>.", UsageError);
        context.Line.ExpectNoOther(arguments: 1);

        await using var provider = context.BuildProvider();
        await ForEachDatabaseAsync(context, provider, target, async database => {
            await database.Runner.BaselineAsync(version, description, streamName, cancellationToken);
            await context.Output.WriteLineAsync(
                $"Recorded {StreamTitle(streamName)} as at version {version}: its steps at or below it are taken as "
                + "applied and never run here.");
        }, cancellationToken);
        return Success;
    }
}
