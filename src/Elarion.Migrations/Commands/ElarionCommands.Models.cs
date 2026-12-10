using Microsoft.Extensions.DependencyInjection;

namespace Elarion.Migrations;

/// <summary>
/// The drift check of the application's models (ADR-0192): every EF Core context the application registers, compared
/// with the schema snapshot by <c>db status</c>, which fails on a difference, and by <c>db snapshot</c>, which reports it
/// against the snapshot it just wrote.
/// </summary>
internal static partial class ElarionCommands {
    /// <summary>
    /// Compares every model the application registers and an <see cref="IModelSchemaDescriber"/> reads with
    /// <paramref name="snapshot"/>, and prints each difference (<c>model</c>), a line for each context that matches, and
    /// what was not compared (<c>note</c>): a model's tables the snapshot lacks, and the snapshot's tables no context maps
    /// beside those they do.
    /// </summary>
    /// <returns>The number of differences.</returns>
    private static async Task<int> CompareModelsAsync(CommandContext context, IServiceProvider provider,
        SchemaSnapshot snapshot) {
        var describers = provider.GetServices<IModelSchemaDescriber>().ToList();
        if (describers.Count == 0) return 0;

        var models = context.Services
            .Where(d => !d.IsKeyedService && describers.Any(x => x.CanDescribe(d.ServiceType)))
            .Select(d => d.ServiceType)
            .Distinct()
            .OrderBy(t => t.FullName, StringComparer.Ordinal)
            .ToList();
        var differences = 0;
        var compared = new List<SchemaTable>();
        foreach (var modelType in models) {
            SchemaSnapshot described;
            try {
                // A scope of the application's services builds the context over the configured connection, never opened.
                var scope = provider.CreateAsyncScope();
                await using (scope.ConfigureAwait(false))
                    described = describers.First(d => d.CanDescribe(modelType))
                        .Describe(scope.ServiceProvider.GetRequiredService(modelType));
            }
            catch (InvalidOperationException ex) {
                await context.Output.WriteLineAsync($"note      {modelType.Name} could not be built, so its model is not compared: {ex.Message}");
                continue;
            }

            var notes = new List<string>();
            var matched = new List<SchemaTable>();
            var found = SchemaDrift.CompareModelWithNotes(snapshot, described, modelType.Name, notes, matched);
            foreach (var difference in found) await context.Output.WriteLineAsync($"model     {difference.Message}");
            // A context that agrees says so, as the database does: without the line a reader cannot tell it was compared.
            if (found.Count == 0 && matched.Count > 0)
                await context.Output.WriteLineAsync(
                    $"{modelType.Name} matches the schema snapshot ({matched.Count} table(s) compared).");
            foreach (var note in notes) await context.Output.WriteLineAsync($"note      {note}");
            differences += found.Count;
            compared.AddRange(matched);
        }

        // The other side: the snapshot's tables beside the compared ones that no context maps. The SQL tier's own tables
        // are among them by design, so it is a note; a table a context stopped mapping by mistake is too.
        var unmapped = SchemaDrift.UnmappedTables(snapshot, compared);
        if (unmapped.Count > 0)
            await context.Output.WriteLineAsync(
                $"note      The snapshot describes {string.Join(", ", unmapped.Select(t => t.QualifiedName))}, which no EF "
                + "Core context maps: the SQL tier's own tables, or tables a context no longer maps; not compared.");

        return differences;
    }
}
