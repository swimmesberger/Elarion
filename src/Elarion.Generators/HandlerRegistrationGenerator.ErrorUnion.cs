using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Elarion.Generators;

// Declared errors as a union (ADR-0170, ADR-0210): a handler whose result is Result<T, TError1, …> runs its pipeline over
// that result. The generator registers the pipeline under the handler's own result, which a caller in process
// resolves, and registers Result<T>, which the transports resolve, as ErrorUnionHandler around it. The result describes
// a declared error itself, through the members the contracts generator writes for each [DeclaredError] type, so
// nothing is generated per handler and nothing is looked up at run time.
public sealed partial class HandlerRegistrationGenerator {
    // The handler's declared result: its type, the success type and the cases in declaration order.
    internal sealed record ErrorUnionInfo(
        string ResultFqn,
        string ValueFqn,
        EquatableArray<ErrorUnionShape.Case> Cases);

    internal static readonly DiagnosticDescriptor ErrorCaseNotDeclaredDescriptor = new(
        "ELRPC017",
        "Error case is not a declared error",
        "Handler '{0}' names '{1}' as an error of its result, but '{1}' is not marked [DeclaredError(code, kind)]; mark "
        + "the type with its code and kind, or return it as an AppError",
        "Elarion.Operations",
        DiagnosticSeverity.Error,
        true);

    internal static readonly DiagnosticDescriptor ErrorCaseDuplicatedDescriptor = new(
        "ELRPC018",
        "Error case repeats another case of the result",
        "Handler '{0}' names '{1}' as an error of its result, which {2}; every case of a result is a distinct type, and "
        + "AppError is always a case",
        "Elarion.Operations",
        DiagnosticSeverity.Error,
        true);

    internal static readonly DiagnosticDescriptor ErrorCaseCodeDuplicatedDescriptor = new(
        "ELRPC019",
        "Two error cases declare the same code",
        "Handler '{0}' names '{1}' and '{2}' as errors of its result, and both declare the code '{3}'; a code names one "
        + "error of an operation",
        "Elarion.Operations",
        DiagnosticSeverity.Error,
        true);

    internal static readonly DiagnosticDescriptor ErrorCaseAlsoProducedDescriptor = new(
        "ELRPC021",
        "Error code declared as a case and with [ProducesError]",
        "Handler '{0}' declares the code '{1}' twice: as the case '{2}' of its result and with [ProducesError]; remove "
        + "the attribute, the case declares the error",
        "Elarion.Operations",
        DiagnosticSeverity.Error,
        true);

    /// <summary>
    /// Reads the handler's result with declared errors, reports what makes a case unusable, and returns what the
    /// emission needs; <see langword="null"/> when the result is a plain <c>Result&lt;T&gt;</c>.
    /// </summary>
    private static ErrorUnionInfo? ParseErrorUnion(
        ClassDeclarationSyntax classDecl,
        INamedTypeSymbol classSymbol,
        ITypeSymbol declaredResponse,
        string handlerFqn,
        ImmutableArray<DiagnosticInfo>.Builder diagnostics) {
        if (!ErrorUnionShape.TryRead(declaredResponse, out var value, out var caseTypes))
            return null;

        var fmt = SymbolDisplayFormat.FullyQualifiedFormat;
        var location = classDecl.Identifier.GetLocation();
        var seen = new List<ITypeSymbol>();
        var byCode = new Dictionary<string, string>(System.StringComparer.Ordinal);
        var cases = ImmutableArray.CreateBuilder<ErrorUnionShape.Case>(caseTypes.Length);
        foreach (var caseType in caseTypes) {
            var display = caseType.ToDisplayString();
            var declared = ErrorUnionShape.ReadCase(caseType);
            cases.Add(declared);

            string? repeats = null;
            if (ErrorUnionShape.IsAppError(caseType)) repeats = "is AppError";
            else if (SymbolEqualityComparer.Default.Equals(caseType, value)) repeats = "is the success type";
            else if (seen.Any(other => SymbolEqualityComparer.Default.Equals(other, caseType))) repeats = "is named twice";
            seen.Add(caseType);
            if (repeats is not null) {
                diagnostics.Add(DiagnosticInfo.Create(
                    ErrorCaseDuplicatedDescriptor, location, handlerFqn, display, repeats));
                continue;
            }

            if (declared.Code is not { } code || declared.Kind is not { } kind) {
                diagnostics.Add(DiagnosticInfo.Create(ErrorCaseNotDeclaredDescriptor, location, handlerFqn, display));
                continue;
            }

            // An invalid code and the kind DecisionRequired are reported where the error is declared (ELRPC020, by the
            // contracts generator); such a case joins no contract here.
            if (!ErrorContractDiscovery.IsValidCode(code) || kind == "DecisionRequired")
                continue;

            if (byCode.TryGetValue(code, out var first)) {
                diagnostics.Add(DiagnosticInfo.Create(
                    ErrorCaseCodeDuplicatedDescriptor, location, handlerFqn, first, display, code));
                continue;
            }

            byCode[code] = display;
        }

        // A code the handler declares as a case and forwards with [ProducesError] has two declarations that can drift.
        var produced = new Dictionary<string, ErrorContractDiscovery.ErrorDeclaration>(System.StringComparer.Ordinal);
        for (var current = classSymbol; current is not null; current = current.BaseType)
            ErrorContractDiscovery.ReadDeclarations(current.GetAttributes(), handlerFqn, _ => null, produced, null);
        foreach (var code in produced.Keys.OrderBy(static code => code, System.StringComparer.Ordinal))
            if (byCode.TryGetValue(code, out var caseDisplay))
                diagnostics.Add(DiagnosticInfo.Create(
                    ErrorCaseAlsoProducedDescriptor, location, handlerFqn, code, caseDisplay));

        return new ErrorUnionInfo(
            declaredResponse.ToDisplayString(fmt),
            value.ToDisplayString(fmt),
            cases.ToImmutable().ToEquatableArray());
    }

    // The innermost handler of the pipeline: the concrete handler itself, whatever result it declares.
    private static string InnermostHandlerExpression(HandlerInfo handler) {
        return $"sp.GetRequiredService<{handler.HandlerFqn}>()";
    }
}
