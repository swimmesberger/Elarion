using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Elarion.Generators;

/// <summary>Checks <c>[RateLimit]</c>: ELRATE001 when it names no policy, so nothing would limit the operation.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class RateLimitAnalyzer : DiagnosticAnalyzer {
    private static readonly DiagnosticDescriptor NoPolicy = new(
        "ELRATE001",
        "[RateLimit] names no policy",
        "[RateLimit] on '{0}' names no policy, so nothing limits the operation; name the policy the host registers with "
        + "AddElarionRateLimit",
        "Elarion.Operations",
        DiagnosticSeverity.Error,
        true);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = ImmutableArray.Create(NoPolicy);

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context) {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(static startContext => {
            if (startContext.Compilation.GetTypeByMetadataName(RateLimitDiscovery.AttributeMetadataName) is not { } rateLimit)
                return;

            startContext.RegisterSymbolAction(
                symbolContext => AnalyzeType(symbolContext, rateLimit), SymbolKind.NamedType);
        });
    }

    private static void AnalyzeType(SymbolAnalysisContext context, INamedTypeSymbol rateLimit) {
        var type = (INamedTypeSymbol)context.Symbol;
        foreach (var attribute in type.GetAttributes()) {
            if (!SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, rateLimit)
                || RateLimitDiscovery.Policy(attribute) is not null)
                continue;

            var location = attribute.ApplicationSyntaxReference?.GetSyntax(context.CancellationToken).GetLocation()
                           ?? type.Locations.FirstOrDefault();
            context.ReportDiagnostic(Diagnostic.Create(NoPolicy, location, type.Name));
        }
    }
}
