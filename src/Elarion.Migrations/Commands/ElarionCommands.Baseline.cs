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

    private static async Task<int> AddMigrationFromModelAsync(CommandContext context, CancellationToken cancellationToken) {
        var name = context.Line.Argument(0)
                   ?? throw new CommandException(
                       "migration add needs a name: migration add <name> --from-dbcontext <context>.", UsageError);
        var modelName = context.Line.Option(FromDbContextOption)!;
        var streamName = context.Line.Option("stream");
        var kindOption = context.Line.Option("kind") ?? "V";
        var outputOption = context.Line.Option("output");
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
        var plan = DescribePlanIfAny(provider);
        if (plan is not null) {
            var stream = plan.FirstOrDefault(s => s.Name == streamName)
                         ?? throw new CommandException(
                             $"The plan has no stream named '{streamName}'; its streams are "
                             + $"{string.Join(", ", plan.Select(s => s.Name is null ? "(application)" : "'" + s.Name + "'"))}.",
                             UsageError);
            var versioned = stream.Steps.Where(s => s.Version is not null && !IsBaselineScript(s)).ToList();
            if (kind == 'V' && versioned.Count > 0)
                throw new CommandException(
                    $"{char.ToUpperInvariant(StreamTitle(streamName)[0])}{StreamTitle(streamName)[1..]} has versioned steps "
                    + $"already ({string.Join(", ", versioned.Select(s => s.Name))}), and a script that creates the whole "
                    + "schema would create what they created. Write it with --kind B, as a baseline script that stands "
                    + "for them on a new database, or write the change as a script of its own.",
                    Failure);
        }
        else if (streamName is not null) {
            throw new CommandException(
                $"The plan has no stream named '{streamName}': it has no step and no stream yet.", UsageError);
        }

        var directory = outputOption ?? MigrationsDirectoryOf(context, provider, streamName);
        if (Directory.Exists(directory)
            && Directory.EnumerateFiles(directory, $"*__{description}.sql").FirstOrDefault() is { } existing)
            throw new CommandException(
                $"{existing} exists already; a create script is written once. Delete it to write it again.", Failure);

        string script;
        var scope = provider.CreateAsyncScope();
        await using (scope.ConfigureAwait(false)) {
            var model = scope.ServiceProvider.GetRequiredService(modelType);
            script = generators.First(g => g.CanGenerate(modelType)).GenerateCreateScript(model);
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
            + $"of {StreamTitle(streamName)}. Embed it like the other scripts. A database whose tables exist already runs "
            + $"'db baseline {version}{streamArgument}' once, before it migrates.");
        return Success;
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

    /// <summary>
    /// Where the scripts of a stream go: the application's in <c>Migrations/</c> of the content root; a module's in the
    /// <c>Migrations/</c> folder under its namespace when its scripts are embedded from the application's own project,
    /// where the namespace below the application's name is the folder.
    /// </summary>
    private static string MigrationsDirectoryOf(CommandContext context, IServiceProvider provider, string? streamName) {
        if (streamName is null)
            return context.DefaultMigrationsDirectory;

        var streams = provider.GetServices<MigrationStream>()
            .Concat(provider.GetService<MigrationRunnerFactory>()?.Options.Streams ?? []);
        var application = context.Environment.ApplicationName;
        var scopes = streams.Where(s => s.Name == streamName).SelectMany(s => s.Scopes).ToList();
        foreach (var scope in scopes) {
            if (!string.Equals(scope.Assembly.GetName().Name, application, StringComparison.Ordinal))
                continue;

            var ns = scope.Namespace ?? application;
            string? folder = ns == application ? ""
                : ns.StartsWith(application + ".", StringComparison.Ordinal) ? ns[(application.Length + 1)..]
                : null;
            if (folder is not null)
                return Path.Combine(context.Environment.ContentRootPath, folder.Replace('.', Path.DirectorySeparatorChar),
                    "Migrations");
        }

        throw new CommandException(
            $"The scripts of stream '{streamName}' are embedded from "
            + (scopes.Count == 0 ? "no assembly" : string.Join(", ", scopes.Select(s => s.Assembly.GetName().Name).Distinct()))
            + $", not under the namespace of this project ({application}); pass --output with the Migrations folder of "
            + "the project that embeds them.",
            UsageError);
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
