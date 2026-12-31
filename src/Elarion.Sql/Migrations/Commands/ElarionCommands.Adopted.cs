using Elarion.Commands;
using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Migrations;

/// <summary>
/// <c>db dump --adopted</c> (ADR-0303, spec 0152): the baseline script of an application whose own steps created a table
/// that a store's stream creates today, for example the settings table that its EF Core migrations made before the store
/// had a stream. On a deployed database the stream found the table and took it over. A new database runs the stream
/// first, so a baseline script that creates the table fails there; this one leaves it out and adds the application's own
/// columns to it.
/// </summary>
internal static partial class ElarionCommands {
    private const string AdoptedFlag = "adopted";

    /// <summary>The kind of an EF Core step, which the adapter defines and core knows by name only.</summary>
    private const string EntityFrameworkKind = "ef";

    /// <summary>
    /// The EF Core migrations a baseline script of <paramref name="stream"/> at <paramref name="version"/> stands for
    /// (ADR-0330); none when it stands for a step of another kind too. EF Core's history says nothing about that step, so a
    /// database could not be recognised by it.
    /// </summary>
    private static IReadOnlyList<string> EntityFrameworkMigrationsUpTo(MigrationStreamInfo stream, MigrationVersion version) {
        var steps = stream.Steps
            .Where(step => !IsBaselineScript(step) && MigrationVersion.TryParse(step.Version ?? "", out var own)
                                                   && own.CompareTo(version) <= 0)
            .ToList();
        return steps.All(step => step.Kind == EntityFrameworkKind) ? [.. steps.Select(step => step.Name)] : [];
    }

    private static string NameEntityFrameworkMigrations(IReadOnlyList<string> ids) {
        return string.Concat(ids.Select(id => $"-- elarion: {MigrationScriptDiscovery.EntityFrameworkMigrationDirective} {id}\n"));
    }

    /// <summary>
    /// Whether the stream keeps its tables beside the application's: it has a name and no schema, as the streams of the
    /// framework's stores have. Its tables are the ones the application's own steps may have created before it.
    /// </summary>
    private static bool IsBesideTheApplication(string? name, string? schema) {
        return name is not null && schema is null;
    }

    /// <summary>
    /// Runs the application's own steps without the streams beside them, as a database went through them that is older than
    /// those streams; the whole plan runs after this. A stream that runs first stays: it creates what these steps may use,
    /// such as the function of search.
    /// </summary>
    private static async Task RunWithoutStreamsBesideAsync(MigrationRunner runner, CancellationToken cancellationToken) {
        runner.OnlyStreams = stream => stream.RunsFirst || !IsBesideTheApplication(stream.Name, stream.Location.Schema);
        try {
            await runner.MigrateAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is MigrationException or System.Data.Common.DbException) {
            throw new CommandException(
                $"{ex.Message}\n--{AdoptedFlag} runs the application's own steps first without the streams that keep their "
                + "tables beside the application's, as a database went through them that is older than those streams. These "
                + "steps do not run without them, so write the baseline script by hand: dump a deployed database without the "
                + "tables of the streams, and add your own columns on them with ALTER TABLE.",
                Failure);
        }
        finally {
            runner.OnlyStreams = null;
        }
    }

    /// <summary>
    /// The tables the streams beside the application create on an empty database: a second throwaway database runs them
    /// alone.
    /// </summary>
    private static async Task<SchemaSnapshot> DescribeStreamsBesideAsync(CommandContext context,
        CancellationToken cancellationToken) {
        await using var configured = context.BuildProvider();
        await using var scratch = await configured.GetRequiredService<IMigrationDatabaseTools>()
            .CreateScratchDatabaseAsync(null, cancellationToken);
        await context.Output.WriteLineAsync($"Migrating {scratch.Name} with the streams beside the application's alone…");
        await using var provider = context.BuildProvider(services => {
            scratch.Redirect(services);
            OneDatabaseRegistration.ApplyAll(services);
        });
        var runner = RequireFrameworkRunner(provider.GetRequiredService<IMigrationRunner>());
        runner.OnlyStreams = stream => IsBesideTheApplication(stream.Name, stream.Location.Schema);
        await runner.MigrateAsync(cancellationToken);
        var streams = await provider.GetRequiredService<IMigrationDatabaseTools>().DescribeAsync(
            new SchemaDescribeOptions { ExcludedHistories = [.. runner.DescribePlan().Select(s => s.History)] },
            cancellationToken);
        if (streams.Tables.Count == 0)
            throw new CommandException(
                $"--{AdoptedFlag} has nothing to leave out: no stream of the plan keeps its tables beside the application's. "
                + "Use 'db dump'.",
                UsageError);
        return streams;
    }

    private static MigrationRunner RequireFrameworkRunner(IMigrationRunner runner) {
        return runner as MigrationRunner
               ?? throw new CommandException(
                   $"db dump --{AdoptedFlag} needs Elarion's migration runner; the application registers {runner.GetType().Name}.",
                   Failure);
    }

    /// <summary>
    /// What <paramref name="deployed"/>, the schema after the whole plan, has beyond <paramref name="streams"/>, the
    /// tables of the streams alone: those tables, and the columns the application's steps gave them.
    /// </summary>
    private static (List<SchemaObjectName> Tables, List<SchemaColumnName> Columns) Adopted(SchemaSnapshot deployed,
        SchemaSnapshot streams) {
        var tables = new List<SchemaObjectName>();
        var columns = new List<SchemaColumnName>();
        foreach (var table in deployed.Tables) {
            if (streams.Tables.FirstOrDefault(t => SchemaNames.Same(t.Schema, table.Schema)
                                                   && SchemaNames.Same(t.Name, table.Name)) is not { } created) continue;

            var name = new SchemaObjectName(table.Schema, table.Name);
            tables.Add(name);
            if (table.Kind != SchemaTableKind.Table) continue;
            columns.AddRange(table.Columns
                .Where(column => !created.Columns.Any(c => SchemaNames.Same(c.Name, column.Name)))
                .Select(column => new SchemaColumnName(name, column.Name)));
        }

        return (tables, columns);
    }

    private static async Task WriteAdoptedAsync(TextWriter output, IReadOnlyList<SchemaObjectName> tables,
        IReadOnlyList<SchemaColumnName> columns) {
        await output.WriteLineAsync(
            $"Left out {tables.Count} table(s) that a stream beside the application's creates: {string.Join(", ", tables)}.");
        await output.WriteLineAsync(columns.Count == 0
            ? "The application has no column of its own on them."
            : $"Added {columns.Count} column(s) of the application's own on them: {string.Join(", ", columns)}.");
        await output.WriteLineAsync(
            "Indexes, constraints and triggers of the application's own on these tables are not in the script; add them by hand.");
    }

    /// <summary>
    /// Refuses a database given with <c>--database</c> on which the plan has run: its steps would not run again, so the
    /// command would describe what an earlier plan left there, or dump nothing.
    /// </summary>
    private static async Task RefuseHistoryAsync(CommandContext context, IMigrationRunner runner, string databaseName,
        CancellationToken cancellationToken) {
        if (runner is not MigrationRunner framework) return;

        var recorded = await framework.FindRecordedHistoriesAsync(cancellationToken);
        if (recorded.Count > 0)
            throw new CommandException(
                $"--database names {databaseName}, which has a migration history ({string.Join(", ", recorded)}). "
                + $"{context.Line.Group} {context.Line.Verb} needs an empty database, since it runs the whole plan there. "
                + "Without the option it creates a throwaway one.",
                Failure);
    }
}
