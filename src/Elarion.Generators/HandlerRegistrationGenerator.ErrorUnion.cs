using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Elarion.Generators;

// Declared errors as a union (ADR-0170): a handler whose result is Result<T, TError1, …> keeps the pipeline on Result<T>.
// The generator wraps the handler in an ErrorUnionHandler that turns a declared error into an AppError carrying the error
// as its data, and registers the handler's own result type as an ErrorUnionCaller over the pipeline, which turns that
// AppError back into its case. Both conversions are generated per handler, from the cases' [DeclaredError], so nothing
// is looked up at run time.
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

    internal static readonly DiagnosticDescriptor DeclaredErrorInvalidDescriptor = new(
        "ELRPC020",
        "Declared error cannot be used",
        "Handler '{0}' names '{1}' as an error of its result, whose [DeclaredError] {2}",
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

            if (!ErrorContractDiscovery.IsValidCode(code)) {
                diagnostics.Add(DiagnosticInfo.Create(
                    DeclaredErrorInvalidDescriptor, location, handlerFqn, display,
                    $"names the code '{code}', which is not valid: use lower-case ASCII letters, digits and underscores "
                    + "in dot-separated segments"));
                continue;
            }

            if (kind == "DecisionRequired") {
                diagnostics.Add(DiagnosticInfo.Create(
                    DeclaredErrorInvalidDescriptor, location, handlerFqn, display,
                    "names the kind DecisionRequired, which [RequiresDecision] declares, because its answers shape the "
                    + "request"));
                continue;
            }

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

    // The innermost handler of the pipeline: the concrete handler itself, or its result converted to Result<T>.
    private static string InnermostHandlerExpression(HandlerInfo handler) {
        var concrete = $"sp.GetRequiredService<{handler.HandlerFqn}>()";
        return handler.ErrorUnion is not { } union
            ? concrete
            : $"new global::Elarion.Pipeline.ErrorUnionHandler<{handler.RequestFqn}, {union.ValueFqn}, {union.ResultFqn}>({concrete}, __ToResult)";
    }

    // The handler's declared result, resolvable by a caller in process: the pipeline seen through the cases.
    private static void AppendErrorUnionCallerRegistration(StringBuilder sb, HandlerInfo handler) {
        if (handler.ErrorUnion is not { } union || handler.EventConsumerKey is not null)
            return;

        sb.AppendLine("        services.Add(new ServiceDescriptor(");
        sb.AppendLine($"            typeof(global::Elarion.Abstractions.IHandler<{handler.RequestFqn}, {union.ResultFqn}>),");
        sb.AppendLine(
            $"            sp => new global::Elarion.Pipeline.ErrorUnionCaller<{handler.RequestFqn}, {union.ValueFqn}, {union.ResultFqn}>(");
        sb.AppendLine(
            $"                sp.GetRequiredService<global::Elarion.Abstractions.IHandler<{handler.RequestFqn}, {handler.ResponseFqn}>>(), __FromResult),");
        sb.AppendLine("            __handlerLifetime));");
    }

    // The two conversions, from the cases' declarations: a declared error becomes an AppError whose data is the error,
    // and an AppError whose data is a case of the result, under that case's code, becomes the case again. The code
    // reads and creates the union through its members (IUnionMembers), not through the union conversions and patterns
    // of C# 15, so it compiles with any compiler that can build the handler, the generator's Roslyn floor included.
    private static void AppendErrorUnionConversions(StringBuilder sb, HandlerInfo handler) {
        if (handler.ErrorUnion is not { } union)
            return;

        var result = handler.ResponseFqn;
        sb.AppendLine();
        sb.AppendLine($"    private static {result} __ToResult({union.ResultFqn} result)");
        sb.AppendLine("    {");
        sb.AppendLine($"        if (result.IsSuccess) return {result}.Success(result.Value);");
        sb.AppendLine($"        return (({union.ResultFqn}.IUnionMembers)result).Value switch");
        sb.AppendLine("        {");
        for (var i = 0; i < union.Cases.Length; i++) {
            var declared = union.Cases[i];
            var kind = declared.Kind is { } k && k != "DecisionRequired" ? k : "Internal";
            var message = declared.HasMessageProperty
                ? $"__case{i}.Message"
                : FormatStringLiteral(declared.Message ?? ErrorUnionShape.DefaultMessage(kind));
            var code = declared.Code is { } c && ErrorContractDiscovery.IsValidCode(c) ? c : "internal";
            sb.AppendLine(
                $"            {declared.Fqn} __case{i} => {result}.Failure(global::Elarion.Abstractions.AppError.Create(global::Elarion.Abstractions.ErrorKind.{kind}, {message}, {FormatStringLiteral(code)}, __case{i})),");
        }

        sb.AppendLine($"            global::Elarion.Abstractions.AppError __error => {result}.Failure(__error),");
        sb.AppendLine($"            _ => {result}.Failure(global::Elarion.Abstractions.AppError.InternalError)");
        sb.AppendLine("        };");
        sb.AppendLine("    }");

        sb.AppendLine();
        sb.AppendLine($"    private static {union.ResultFqn} __FromResult({result} result)");
        sb.AppendLine("    {");
        var create = $"{union.ResultFqn}.IUnionMembers.Create";
        sb.AppendLine($"        if (result.IsSuccess) return {create}(result.Value);");
        sb.AppendLine("        var __error = result.Error;");
        for (var i = 0; i < union.Cases.Length; i++) {
            var declared = union.Cases[i];
            if (declared.Code is not { } code)
                continue;

            sb.AppendLine(
                $"        if (__error.Data is {declared.Fqn} __case{i} && __error.Code == {FormatStringLiteral(code)}) return {create}(__case{i});");
        }

        sb.AppendLine($"        return {create}(__error);");
        sb.AppendLine("    }");
    }
}
