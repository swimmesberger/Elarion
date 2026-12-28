using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Elarion.Generators;

/// <summary>
/// Reports <c>ELJRN005</c>: a type that derives from a journal and has no <c>[JournalEntry]</c> (spec 0113, FR-003). An
/// <c>IJournal</c> takes it by its type, and the append would fail at run time.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class JournalEntryAnalyzer : DiagnosticAnalyzer {
    private static readonly DiagnosticDescriptor MissingEntryDescriptor = new(
        "ELJRN005",
        "A type that derives from a journal is no entry of it",
        "'{0}' derives from the journal '{1}' and has no [JournalEntry], so an append of it would fail at run time; mark it with "
        + "[JournalEntry(\"name\")], in the assembly of the journal",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        ImmutableArray.Create(MissingEntryDescriptor);

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context) {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(static start => {
            if (start.Compilation.GetTypeByMetadataName(JournalRegistrationGenerator.JournalAttributeMetadataName) is null) return;

            start.RegisterSymbolAction(static symbol => Analyze(symbol), SymbolKind.NamedType);
        });
    }

    private static void Analyze(SymbolAnalysisContext context) {
        if (context.Symbol is not INamedTypeSymbol { TypeKind: TypeKind.Class, IsAbstract: false, BaseType: { } parent } type
            || JournalRegistrationGenerator.JournalOf(parent) is not { } journal
            || JournalRegistrationGenerator.AttributeOf(type, JournalRegistrationGenerator.EntryAttributeMetadataName) is not null
            || JournalRegistrationGenerator.AttributeOf(type, JournalRegistrationGenerator.JournalAttributeMetadataName) is not null)
            return;

        context.ReportDiagnostic(Diagnostic.Create(MissingEntryDescriptor, type.Locations.FirstOrDefault(),
            type.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat), journal.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat)));
    }
}
