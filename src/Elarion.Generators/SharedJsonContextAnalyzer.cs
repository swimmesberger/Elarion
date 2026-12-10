using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Elarion.Generators;

/// <summary>
/// ELRPC030: an <c>[assembly: SharedJsonContext]</c> that names a type no module of another assembly can contribute
/// (ADR-0180). The modules of a referencing assembly read the attribute from this assembly's metadata and ignore such
/// an entry, so the types it lists would be described again in every module; this refuses it where it is written.
/// </summary>
/// <remarks>
/// A usable shared context is a public, non-generic, non-abstract <c>JsonSerializerContext</c>, public along its
/// containing types, with a public static <c>Default</c>, as System.Text.Json's generator writes it for a public
/// partial context (<see cref="JsonMetadataPlanner.IsUsableSharedContext"/>).
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class SharedJsonContextAnalyzer : DiagnosticAnalyzer {
    /// <summary>The diagnostic's id.</summary>
    public const string DiagnosticId = "ELRPC030";

    private static readonly DiagnosticDescriptor UnusableSharedContext = new(
        DiagnosticId,
        "Shared JSON context cannot be contributed by a module",
        "[assembly: SharedJsonContext] names '{0}', which a module of another assembly cannot contribute; name a public "
        + "JsonSerializerContext with a public static Default, as System.Text.Json's generator writes for a public "
        + "partial context",
        "Elarion.Operations",
        DiagnosticSeverity.Error,
        true,
        customTags: WellKnownDiagnosticTags.CompilationEnd);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        ImmutableArray.Create(UnusableSharedContext);

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context) {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationAction(static compilationContext => {
            foreach (var attribute in compilationContext.Compilation.Assembly.GetAttributes()) {
                if (attribute.AttributeClass?.ToDisplayString() != JsonMetadataPlanner.SharedJsonContextAttribute
                    || attribute.ConstructorArguments.Length == 0
                    || attribute.ConstructorArguments[0].Value is not ITypeSymbol named
                    || named is INamedTypeSymbol type && JsonMetadataPlanner.IsUsableSharedContext(type))
                    continue;

                var location = attribute.ApplicationSyntaxReference?.GetSyntax(compilationContext.CancellationToken)
                    .GetLocation() ?? Location.None;
                compilationContext.ReportDiagnostic(Diagnostic.Create(
                    UnusableSharedContext,
                    location,
                    named.ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat)));
            }
        });
    }
}
