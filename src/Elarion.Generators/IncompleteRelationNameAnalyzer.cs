using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Elarion.Generators;

/// <summary>
/// Warns where the SQL text of a module's code completes a relation name at run time (<c>ELMOD035</c>, ADR-0248, spec
/// 0089 FR-017 to FR-019): beside an interpolated or a concatenated value, a format placeholder, or before a dot that
/// leads nowhere. The build cannot read such a name, so <see cref="ModuleReadDiscovery"/> records no read of it and
/// checks nothing against the module boundary.
/// </summary>
/// <remarks>
/// <para>
/// An analyzer, not the read generator, reports it for code, because the warning is expected on legitimate code (a
/// module's own partition, a table per period, a table set chosen at run time) and must be suppressible where it stands:
/// a generator's diagnostic carries a location the pipeline rebuilt from a path and a span, without the syntax tree a
/// <c>#pragma warning disable</c> is read from. The read generator still reports it for a migration script, which has no
/// pragma.
/// </para>
/// <para>
/// The text is read as the read generator reads it (<see cref="ModuleSqlText"/>), once per text, at its first name the
/// text completes; membership is ADR-0140's, as the read generator applies it: the module the assembly is a part of, or
/// the module whose namespace contains the type. Code of no module, and generated code, is not reported.
/// </para>
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class IncompleteRelationNameAnalyzer : DiagnosticAnalyzer {
    internal static readonly DiagnosticDescriptor Descriptor = new(
        "ELMOD035",
        "A module completes a relation name at run time",
        "Module '{0}' completes the relation name '{1}' at run time, so the build cannot read which relation the "
        + "statement names nor check it against the module boundary. Write the name out, or suppress this warning where "
        + "the name is one of the module's own relations (a partition, a table per period), and test the statement on a "
        + "host that runs as the module.",
        "Elarion.Modules",
        DiagnosticSeverity.Warning,
        true,
        "The build reads the relations a module's SQL text names to check the module boundary (ADR-0171). A name the text "
        + "holds only a part of, beside an interpolated or a concatenated value or a format placeholder, or before a dot "
        + "that leads nowhere, is completed at run time: the build reports no read of it, and a host of several modules "
        + "lets it through. A host that runs as the module is refused another module's private relation by the database "
        + "(ADR-0248). Reported once per text, at its first such name; a computed value where a value stands is no name. "
        + "Suppress it in code with #pragma warning disable ELMOD035 around the text; a migration script has no pragma, so "
        + "its warning is switched off for the project (NoWarn).");

    private static readonly ImmutableArray<DiagnosticDescriptor> SupportedDiagnosticsArray =
        ImmutableArray.Create(Descriptor);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => SupportedDiagnosticsArray;

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context) {
        context.EnableConcurrentExecution();
        // Generated code is not scanned, as the read generator does not see it.
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(start => {
            if (!ElarionBuildProperties.IsGenerationEnabled(start.Options.AnalyzerConfigOptionsProvider.GlobalOptions))
                return;

            var compilation = start.Compilation;
            IReadOnlyList<ModuleScanner.Module> modules;
            if (ModuleMembership.ReadAssemblyModule(compilation.Assembly) is { IsContracts: false } part)
                modules = [ModuleScanner.CreatePart(part.Name, string.Empty)];
            else if (compilation.GetTypeByMetadataName(ElarionGeneratorConventions.AppModuleAttribute) is { } appModule)
                modules = ModuleBoundaryAnalyzer.CollectModules(compilation, appModule, start.CancellationToken);
            else
                return;

            if (modules.Count == 0)
                return;

            start.RegisterSyntaxNodeAction(
                node => Analyze(node, modules),
                SyntaxKind.StringLiteralExpression,
                SyntaxKind.InterpolatedStringExpression,
                SyntaxKind.AddExpression);
        });
    }

    private static void Analyze(SyntaxNodeAnalysisContext context, IReadOnlyList<ModuleScanner.Module> modules) {
        // A text of a type's own: the read generator reads the strings of type declarations only.
        if (context.Node.FirstAncestorOrSelf<BaseTypeDeclarationSyntax>() is not TypeDeclarationSyntax type)
            return;

        if (ModuleSqlText.TextOf(context.Node, context.SemanticModel, context.CancellationToken) is not { } text ||
            !SqlRelationScanner.StartsLikeSql(text, SqlRelationScanner.Hole))
            return;

        var skipped = new List<SqlRelationScanner.Incomplete>();
        SqlRelationScanner.Scan(text, true, skipped);
        if (skipped.Count == 0 ||
            context.SemanticModel.GetDeclaredSymbol(type, context.CancellationToken) is not INamedTypeSymbol symbol)
            return;

        var ns = symbol.ContainingNamespace is { IsGlobalNamespace: false } containing
            ? containing.ToDisplayString()
            : string.Empty;
        // Code of no module reads across no module boundary (FR-018).
        if (ModuleScanner.FindBest(ns, modules) is not { } module)
            return;

        context.ReportDiagnostic(Diagnostic.Create(Descriptor, context.Node.GetLocation(), module.Name,
            ModuleSqlText.Fragment(text, skipped[0])));
    }
}
