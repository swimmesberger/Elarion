using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Elarion.EntityFrameworkCore.Generators;

/// <summary>
/// Reports a migration whose Designer file takes its model from the model snapshot although a later migration of
/// the same context exists (<c>ELEFC005</c>): the state a merge of two branches that each added a migration leaves.
/// </summary>
/// <remarks>
/// <para>
/// <c>Elarion.EntityFrameworkCore.Design</c> writes the newest migration's Designer file with a <c>TargetModel</c>
/// that returns the snapshot's model, which is right for the newest migration only; the next
/// <c>dotnet ef migrations add</c> gives it a model of its own. Two branches that each add a migration on the same
/// base both write such a file, and git merges them without a conflict. The older of the two then throws as soon as
/// its model is read, at the first migrate, script or test. This analyzer says so when the merged code is built,
/// with the same rule the file applies at run time: a later migration id of the same context, compared ordinally
/// and ignoring case.
/// </para>
/// <para>
/// Designer files are generated code, so the analyzer reads and reports in generated code.
/// </para>
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class MigrationDesignerSnapshotAnalyzer : DiagnosticAnalyzer {
    private const string MigrationAttributeMetadataName = "Microsoft.EntityFrameworkCore.Migrations.MigrationAttribute";

    private const string DbContextAttributeMetadataName = "Microsoft.EntityFrameworkCore.Infrastructure.DbContextAttribute";

    private static readonly DiagnosticDescriptor StaleSnapshotDesigner = new(
        "ELEFC005",
        "Migration takes its model from the snapshot although a later migration exists",
        "The Designer file of migration '{0}' takes its model from the model snapshot, which is the newest migration's "
        + "model only, but '{1}' of the same context is newer; delete the files of '{1}', restore the snapshot it was "
        + "generated from and add it again with 'dotnet ef migrations add'",
        "Elarion.EntityFrameworkCore",
        DiagnosticSeverity.Warning,
        true,
        "Elarion.EntityFrameworkCore.Design writes the newest migration's Designer file so that its TargetModel is the "
        + "model snapshot's, and rewrites it when the next migration is added. Two branches that each added a "
        + "migration leave two such files after a merge; the older one throws when its model is read. Add the newer "
        + "migration again on top of the merged snapshot, as EF Core asks after such a merge anyway.",
        customTags: WellKnownDiagnosticTags.CompilationEnd);

    private static readonly ImmutableArray<DiagnosticDescriptor> SupportedDiagnosticsArray =
        ImmutableArray.Create(StaleSnapshotDesigner);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => SupportedDiagnosticsArray;

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context) {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.Analyze | GeneratedCodeAnalysisFlags.ReportDiagnostics);
        context.RegisterCompilationStartAction(start => {
            var migrationAttribute = start.Compilation.GetTypeByMetadataName(MigrationAttributeMetadataName);
            var contextAttribute = start.Compilation.GetTypeByMetadataName(DbContextAttributeMetadataName);
            if (migrationAttribute is null || contextAttribute is null)
                return;

            var migrations = new ConcurrentBag<Migration>();
            start.RegisterSymbolAction(
                symbol => {
                    if (Describe((INamedTypeSymbol)symbol.Symbol, migrationAttribute, contextAttribute) is { } migration)
                        migrations.Add(migration);
                },
                SymbolKind.NamedType);
            start.RegisterCompilationEndAction(end => Report(end, migrations));
        });
    }

    private static Migration? Describe(
        INamedTypeSymbol type, INamedTypeSymbol migrationAttribute, INamedTypeSymbol contextAttribute) {
        string? id = null;
        ITypeSymbol? context = null;
        foreach (var attribute in type.GetAttributes()) {
            if (SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, migrationAttribute)
                && attribute.ConstructorArguments.Length == 1
                && attribute.ConstructorArguments[0].Value is string value)
                id = value;
            else if (SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, contextAttribute)
                     && attribute.ConstructorArguments.Length == 1
                     && attribute.ConstructorArguments[0].Value is ITypeSymbol contextType)
                context = contextType;
        }

        if (id is null || context is null)
            return null;

        // The snapshot-backed Designer file declares the TargetModel override; a whole one builds the model instead.
        var fromSnapshot = type.GetMembers("TargetModel")
            .OfType<IPropertySymbol>()
            .FirstOrDefault(property => property.IsOverride && !property.IsStatic);
        return new Migration(id, context, fromSnapshot?.Locations.FirstOrDefault(location => location.IsInSource));
    }

    private static void Report(CompilationAnalysisContext context, IEnumerable<Migration> migrations) {
        foreach (var ofContext in migrations.GroupBy(migration => migration.Context, SymbolEqualityComparer.Default)) {
            var ordered = ofContext.OrderBy(migration => migration.Id, StringComparer.OrdinalIgnoreCase).ToList();
            for (var index = 0; index < ordered.Count; index++) {
                if (ordered[index].SnapshotLocation is not { } location)
                    continue;

                var later = ordered.Skip(index + 1)
                    .FirstOrDefault(other => StringComparer.OrdinalIgnoreCase.Compare(other.Id, ordered[index].Id) > 0);
                if (later is not null)
                    context.ReportDiagnostic(Diagnostic.Create(StaleSnapshotDesigner, location, ordered[index].Id, later.Id));
            }
        }
    }

    private sealed class Migration {
        public Migration(string id, ITypeSymbol context, Location? snapshotLocation) {
            Id = id;
            Context = context;
            SnapshotLocation = snapshotLocation;
        }

        public string Id { get; }

        public ITypeSymbol Context { get; }

        // Where the TargetModel override is declared, for a Designer file that takes its model from the snapshot.
        public Location? SnapshotLocation { get; }
    }
}
