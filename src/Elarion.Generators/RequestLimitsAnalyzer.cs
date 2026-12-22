using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Elarion.Generators;

/// <summary>
/// Checks <c>[RequestLimits]</c>: ELHTTP010 when it names no limit, and ELHTTP011 when no transport of the handler
/// reads a request body, so nothing enforces it.
/// </summary>
/// <remarks>
/// A <see cref="DiagnosticAnalyzer"/> (not a generator) because the declaration may sit on a class no transport generator
/// looks at, which is exactly the second case. An abstract class is not checked for a transport: a handler that derives
/// from it has its own.
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class RequestLimitsAnalyzer : DiagnosticAnalyzer {
    private static readonly DiagnosticDescriptor InvalidLimit = new(
        "ELHTTP010",
        "[RequestLimits] names no limit",
        "[RequestLimits] on '{0}' names no limit, so the handler takes whatever the server does; set MaxBytes to a "
        + "positive number of bytes",
        "Elarion.Http",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor UnenforcedLimit = new(
        "ELHTTP011",
        "[RequestLimits] is not enforced",
        "[RequestLimits] on '{0}' is not enforced: the handler has neither an [HttpEndpoint] that reads a request body nor "
        + "an [Operation] on the operation wire, and MCP and connections do not apply it; remove it, or put the handler on a "
        + "transport that does",
        "Elarion.Http",
        DiagnosticSeverity.Warning,
        true);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        ImmutableArray.Create(InvalidLimit, UnenforcedLimit);

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context) {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(static startContext => {
            var requestLimits = startContext.Compilation.GetTypeByMetadataName(RequestLimitsDiscovery.AttributeMetadataName);
            if (requestLimits is null)
                return;

            startContext.RegisterSymbolAction(
                symbolContext => AnalyzeType(symbolContext, requestLimits), SymbolKind.NamedType);
        });
    }

    private static void AnalyzeType(SymbolAnalysisContext context, INamedTypeSymbol requestLimits) {
        var type = (INamedTypeSymbol)context.Symbol;
        foreach (var attribute in type.GetAttributes()) {
            if (!SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, requestLimits))
                continue;

            var location = attribute.ApplicationSyntaxReference?.GetSyntax(context.CancellationToken).GetLocation()
                           ?? type.Locations.FirstOrDefault();
            if (RequestLimitsDiscovery.MaxBytes(attribute) is null)
                context.ReportDiagnostic(Diagnostic.Create(InvalidLimit, location, type.Name));
            else if (!type.IsAbstract && !IsEnforced(type))
                context.ReportDiagnostic(Diagnostic.Create(UnenforcedLimit, location, type.Name));
        }
    }

    private static bool IsEnforced(INamedTypeSymbol type) {
        foreach (var attribute in type.GetAttributes())
            switch (attribute.AttributeClass?.ToDisplayString()) {
                case RpcMethodEmission.OperationAttributeMetadataName when RpcMethodEmission.ReadTransports(attribute, type).OnRpc:
                case HttpEndpointEmission.HttpEndpointAttributeMetadataName
                    when HttpEndpointEmission.ReadsRequestBody(type, attribute):
                    return true;
            }

        return false;
    }
}
