using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Elarion.Sql.Generators;

/// <summary>
/// Reports text that is not a compile-time constant where it becomes SQL text exactly (<c>ELSQL042</c>, ADR-0159):
/// the argument of <c>SqlStatement.Verbatim</c>, and the table and column of a <c>SqlColumn&lt;TRecord&gt;</c> made by
/// hand. These are the only places where text that is not a literal enters a statement, in the role of jOOQ's checker
/// for its plain-SQL API.
/// </summary>
/// <remarks>
/// A constant (a literal, a <c>const</c>, a constant interpolated string, a generated column constant) is trusted: it is
/// part of the program. Anything else may carry a request's text, so a call that splices it needs a reason, written as
/// a suppression with a justification on the member, the type or the assembly
/// (<c>[SuppressMessage("Elarion.Sql", "ELSQL042", Justification = "…")]</c>). Generated code is not analyzed. Severity
/// is Warning, enforced under <c>TreatWarningsAsErrors</c>, as <c>ELSQL012</c> is.
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class SqlVerbatimAnalyzer : DiagnosticAnalyzer {
    private static readonly DiagnosticDescriptor TextNotConstant = new(
        "ELSQL042",
        "SQL text is not a compile-time constant",
        "'{0}' splices text that is not a compile-time constant into SQL; use a constant, a parameter (interpolate the "
        + "value), or a column token, or suppress ELSQL042 with a justification that says why the text is trusted",
        "Elarion.Sql",
        DiagnosticSeverity.Warning,
        true,
        "SqlStatement.Verbatim and a hand-made SqlColumn<TRecord> splice their text into a statement exactly. Text that is "
        + "not a compile-time constant may carry a request's text, which is an injection. A value belongs in a parameter, a "
        + "column name in a column token, and a sort column in a SqlOrderBy; where the text is trusted (a schema name from "
        + "configuration), suppress the diagnostic on that member with a justification.");

    private static readonly ImmutableArray<DiagnosticDescriptor> SupportedDiagnosticsArray = ImmutableArray.Create(TextNotConstant);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => SupportedDiagnosticsArray;

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context) {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(start => {
            // Matched by symbol: a compilation that does not reference Elarion.Sql registers nothing.
            var statement = start.Compilation.GetTypeByMetadataName("Elarion.Sql.SqlStatement");
            var column = start.Compilation.GetTypeByMetadataName("Elarion.Sql.SqlColumn`1");
            if (statement is null) return;

            start.RegisterOperationAction(operation => {
                var invocation = (IInvocationOperation)operation.Operation;
                if (invocation.TargetMethod is { Name: "Verbatim", IsStatic: true }
                    && SymbolEqualityComparer.Default.Equals(invocation.TargetMethod.ContainingType, statement))
                    Report(operation, invocation.Arguments, "SqlStatement.Verbatim");
            }, OperationKind.Invocation);

            if (column is not null)
                start.RegisterOperationAction(operation => {
                    var creation = (IObjectCreationOperation)operation.Operation;
                    if (creation.Constructor?.ContainingType is { } type
                        && SymbolEqualityComparer.Default.Equals(type.OriginalDefinition, column))
                        Report(operation, creation.Arguments, "new SqlColumn<" + type.TypeArguments[0].Name + ">");
                }, OperationKind.ObjectCreation);
        });
    }

    private static void Report(OperationAnalysisContext context, ImmutableArray<IArgumentOperation> arguments, string call) {
        foreach (var argument in arguments) {
            if (argument.Parameter?.Type.SpecialType != SpecialType.System_String) continue;
            if (argument.Value.ConstantValue.HasValue) continue;

            context.ReportDiagnostic(Diagnostic.Create(TextNotConstant, argument.Value.Syntax.GetLocation(), call));
        }
    }
}
