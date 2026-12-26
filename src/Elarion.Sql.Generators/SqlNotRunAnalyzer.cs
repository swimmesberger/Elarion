using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Elarion.Sql.Generators;

/// <summary>
/// Reports a statement batch that is created and never run, and a declared query that is called and never run
/// (<c>ELSQL079</c>): neither reaches the database, and when it only writes, nothing else tells.
/// </summary>
/// <remarks>
/// The rule looks at one member: a local that starts as <c>CreateBatch()</c> or as the call of a <c>[SqlQuery]</c> method, and
/// such a value no variable holds. One that leaves the member's sight (returned, passed on, stored, assigned to again) may be
/// run elsewhere and is not reported, nor is one that only some paths run. Adding statements to a batch does not run it.
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class SqlNotRunAnalyzer : DiagnosticAnalyzer {
    private const string BatchMetadataName = "Elarion.Sql.SqlBatch";
    private const string ExtensionsMetadataName = "Elarion.Sql.SqlBatchExtensions";
    private const string QueryMetadataName = "Elarion.Sql.SqlQueryAttribute";
    private const string CreateMethod = "CreateBatch";
    private const string RunMethod = "RunAsync";

    private static readonly DiagnosticDescriptor NotRun = new(
        "ELSQL079",
        "A statement batch or a declared query is never run",
        "{0}",
        "Elarion.Sql",
        DiagnosticSeverity.Warning,
        true,
        "Creating a batch, adding a statement to it and calling a declared query's method send nothing: RunAsync does. A batch "
        + "or a query that a member creates and neither runs, returns nor passes on does nothing.");

    private const string BatchNotRun =
        "The statement batch is created and never run, so none of its statements reaches the database; await its RunAsync "
        + "before its results are read";

    private const string QueryNotRun =
        "The declared query '{0}' is called and never run, so it does not reach the database; await db.RunAsync({0}(…), "
        + "cancellationToken), or add it to a statement batch";

    private static readonly ImmutableArray<DiagnosticDescriptor> SupportedDiagnosticsArray = ImmutableArray.Create(NotRun);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => SupportedDiagnosticsArray;

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context) {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(static start => {
            var batch = start.Compilation.GetTypeByMetadataName(BatchMetadataName);
            var extensions = start.Compilation.GetTypeByMetadataName(ExtensionsMetadataName);
            var query = start.Compilation.GetTypeByMetadataName(QueryMetadataName);
            if (batch is null || extensions is null || query is null) return;

            start.RegisterOperationBlockStartAction(block => {
                // A lambda or a local function is part of its member's block, so a batch that one of them runs counts.
                var created = new List<(ILocalSymbol Local, Location Location, string Message)>();
                var used = new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default);
                var gate = new object();
                block.RegisterOperationAction(operation => {
                    var invocation = (IInvocationOperation)operation.Operation;
                    if (MessageFor(invocation, extensions, query) is not { } message) return;

                    var value = ThroughConversions(invocation);
                    if (value.Parent is IExpressionStatementOperation || IsOnlyAddedTo(value, batch)) {
                        operation.ReportDiagnostic(Diagnostic.Create(NotRun, invocation.Syntax.GetLocation(), message));
                    }
                    else if (value.Parent is IVariableInitializerOperation { Parent: IVariableDeclaratorOperation declarator }) {
                        lock (gate) created.Add((declarator.Symbol, invocation.Syntax.GetLocation(), message));
                    }
                }, OperationKind.Invocation);
                block.RegisterOperationAction(operation => {
                    var reference = (ILocalReferenceOperation)operation.Operation;
                    if (IsOnlyAddedTo(reference, batch)) return;
                    // What a batch says about itself does not run it.
                    if (reference.Parent is IPropertyReferenceOperation && IsBatch(reference.Local.Type, batch)) return;

                    lock (gate) used.Add(reference.Local);
                }, OperationKind.LocalReference);
                block.RegisterOperationBlockEndAction(end => {
                    foreach (var (local, location, message) in created)
                        if (!used.Contains(local))
                            end.ReportDiagnostic(Diagnostic.Create(NotRun, location, message));
                });
            });
        });
    }

    // What to say when the call's value goes nowhere, or null when the call creates neither a batch nor a declared query.
    private static string? MessageFor(IInvocationOperation invocation, INamedTypeSymbol extensions, INamedTypeSymbol query) {
        var method = invocation.TargetMethod;
        if (method.Name == CreateMethod
            && SymbolEqualityComparer.Default.Equals((method.ReducedFrom ?? method).ContainingType, extensions))
            return BatchNotRun;

        return (method.ReducedFrom ?? method).GetAttributes()
            .Any(attribute => SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, query))
            ? string.Format(System.Globalization.CultureInfo.InvariantCulture, QueryNotRun, method.Name)
            : null;
    }

    // Whether the batch is used only to add a statement: by a method of its own other than RunAsync.
    private static bool IsOnlyAddedTo(IOperation used, INamedTypeSymbol batch) {
        return used.Parent is IInvocationOperation call && ReferenceEquals(call.Instance, used)
                                                        && call.TargetMethod.Name != RunMethod
                                                        && IsBatch(call.TargetMethod.ContainingType, batch);
    }

    private static bool IsBatch(ITypeSymbol type, INamedTypeSymbol batch) {
        return SymbolEqualityComparer.Default.Equals(type, batch);
    }

    private static IOperation ThroughConversions(IOperation value) {
        while (value.Parent is IConversionOperation or IParenthesizedOperation) value = value.Parent;
        return value;
    }
}
