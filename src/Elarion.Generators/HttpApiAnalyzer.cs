using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Elarion.Generators;

/// <summary>
/// Checks <c>[HttpApi]</c> (ADR-0233): ELHTTP012 when its name has a character other than a letter, a digit, <c>-</c>,
/// <c>_</c> or <c>.</c>; ELHTTP013 when it is on a class that is neither an <c>[AppModule]</c> nor an
/// <c>[HttpEndpoint]</c> handler, where it puts no route anywhere.
/// </summary>
/// <remarks>
/// The name becomes an OpenAPI document's name and a part of its URL (<c>/openapi/{name}.json</c>), so it keeps to the
/// characters every document tool accepts. A <see cref="DiagnosticAnalyzer"/>, because nothing is emitted for either.
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class HttpApiAnalyzer : DiagnosticAnalyzer {
    private const string HttpApiAttributeMetadataName = "Elarion.Abstractions.HttpApiAttribute";
    private const string HttpEndpointAttributeMetadataName = "Elarion.Abstractions.HttpEndpointAttribute";
    private const string AppModuleAttributeMetadataName = "Elarion.Abstractions.Modules.AppModuleAttribute";

    internal static readonly DiagnosticDescriptor InvalidName = new(
        "ELHTTP012",
        "Invalid HTTP API name",
        "The HTTP API name '{0}' on '{1}' must be letters, digits, '-', '_' and '.'",
        "Elarion.Http",
        DiagnosticSeverity.Error,
        true);

    internal static readonly DiagnosticDescriptor NoRoutes = new(
        "ELHTTP013",
        "[HttpApi] on a class without routes",
        "[HttpApi] on '{0}' puts no route into an HTTP API: put it on an [AppModule] class or an [HttpEndpoint] handler",
        "Elarion.Http",
        DiagnosticSeverity.Warning,
        true);

    private static readonly ImmutableArray<DiagnosticDescriptor> SupportedDiagnosticsArray =
        ImmutableArray.Create(InvalidName, NoRoutes);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => SupportedDiagnosticsArray;

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context) {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(static startContext => {
            var compilation = startContext.Compilation;
            if (compilation.GetTypeByMetadataName(HttpApiAttributeMetadataName) is not { } httpApi)
                return;

            var httpEndpoint = compilation.GetTypeByMetadataName(HttpEndpointAttributeMetadataName);
            var appModule = compilation.GetTypeByMetadataName(AppModuleAttributeMetadataName);
            startContext.RegisterSymbolAction(
                symbolContext => AnalyzeType(symbolContext, httpApi, httpEndpoint, appModule),
                SymbolKind.NamedType);
        });
    }

    /// <summary>Whether <paramref name="name"/> is a valid HTTP API name.</summary>
    internal static bool IsValidName(string? name) {
        if (string.IsNullOrEmpty(name))
            return false;

        foreach (var c in name!)
            if (!(c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_' or '.'))
                return false;

        return true;
    }

    private static void AnalyzeType(
        SymbolAnalysisContext context,
        INamedTypeSymbol httpApi,
        INamedTypeSymbol? httpEndpoint,
        INamedTypeSymbol? appModule) {
        AttributeData? declared = null;
        var hasRoutes = false;
        foreach (var attribute in context.Symbol.GetAttributes()) {
            if (SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, httpApi))
                declared = attribute;
            else if (SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, httpEndpoint)
                     || SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, appModule))
                hasRoutes = true;
        }

        if (declared is null)
            return;

        var location = declared.ApplicationSyntaxReference?.GetSyntax(context.CancellationToken).GetLocation()
                       ?? context.Symbol.Locations.FirstOrDefault();
        var name = declared.ConstructorArguments.Length == 1 ? declared.ConstructorArguments[0].Value as string : null;
        if (!IsValidName(name))
            context.ReportDiagnostic(Diagnostic.Create(InvalidName, location, name ?? "null", context.Symbol.Name));
        if (!hasRoutes)
            context.ReportDiagnostic(Diagnostic.Create(NoRoutes, location, context.Symbol.Name));
    }
}
