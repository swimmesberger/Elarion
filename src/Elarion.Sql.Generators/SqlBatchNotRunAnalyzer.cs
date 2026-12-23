using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Elarion.Sql.Generators;

/// <summary>
/// Reports a statement batch that is created and never run (<c>ELSQL079</c>): its statements reach no database, and
/// when they only write, nothing else tells.
/// </summary>
/// <remarks>
/// The rule looks at one member: a local that starts as <c>CreateBatch()</c>, and a batch no variable holds. A batch that
/// leaves the member's sight (returned, passed on, stored, assigned to again) may be run elsewhere and is not reported, nor
/// is one whose <c>RunAsync</c> only some paths reach.
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class SqlBatchNotRunAnalyzer : DiagnosticAnalyzer {
    private const string BatchMetadataName = "Elarion.Sql.SqlBatch";
    private const string ExtensionsMetadataName = "Elarion.Sql.SqlBatchExtensions";
    private const string CreateMethod = "CreateBatch";
    private const string RunMethod = "RunAsync";

    private static readonly DiagnosticDescriptor BatchNotRun = new(
        "ELSQL079",
        "A statement batch is never run",
        "The statement batch is created and never run, so none of its statements reaches the database; await its RunAsync "
        + "before its results are read",
        "Elarion.Sql",
        DiagnosticSeverity.Warning,
        true,
        "Adding a statement to a batch sends nothing: RunAsync sends all of them. A batch that a member creates and "
        + "neither runs, returns nor passes on does nothing.");

    private static readonly ImmutableArray<DiagnosticDescriptor> SupportedDiagnosticsArray =
        ImmutableArray.Create(BatchNotRun);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => SupportedDiagnosticsArray;

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context) {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(static start => {
            var batch = start.Compilation.GetTypeByMetadataName(BatchMetadataName);
            var extensions = start.Compilation.GetTypeByMetadataName(ExtensionsMetadataName);
            if (batch is null || extensions is null) return;

            start.RegisterOperationBlockStartAction(block => {
                // A lambda or a local function is part of its member's block, so a batch that one of them runs counts.
                var created = new List<(ILocalSymbol Local, Location Location)>();
                var used = new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default);
                var gate = new object();
                block.RegisterOperationAction(operation => {
                    var invocation = (IInvocationOperation)operation.Operation;
                    if (!IsCreate(invocation, extensions)) return;

                    var value = ThroughConversions(invocation);
                    if (value.Parent is IExpressionStatementOperation
                        || (value.Parent is IInvocationOperation call && IsOnlyAdded(value, call, batch))) {
                        operation.ReportDiagnostic(Diagnostic.Create(BatchNotRun, invocation.Syntax.GetLocation()));
                    }
                    else if (value.Parent is IVariableInitializerOperation { Parent: IVariableDeclaratorOperation declarator }) {
                        lock (gate) created.Add((declarator.Symbol, invocation.Syntax.GetLocation()));
                    }
                }, OperationKind.Invocation);
                block.RegisterOperationAction(operation => {
                    var reference = (ILocalReferenceOperation)operation.Operation;
                    if (!SymbolEqualityComparer.Default.Equals(reference.Local.Type, batch)) return;
                    if (reference.Parent is IInvocationOperation call && IsOnlyAdded(reference, call, batch)) return;
                    // What a batch says about itself does not run it.
                    if (reference.Parent is IPropertyReferenceOperation) return;

                    lock (gate) used.Add(reference.Local);
                }, OperationKind.LocalReference);
                block.RegisterOperationBlockEndAction(end => {
                    foreach (var (local, location) in created)
                        if (!used.Contains(local))
                            end.ReportDiagnostic(Diagnostic.Create(BatchNotRun, location));
                });
            });
        });
    }

    private static bool IsCreate(IInvocationOperation invocation, INamedTypeSymbol extensions) {
        var method = invocation.TargetMethod;
        return method.Name == CreateMethod
               && SymbolEqualityComparer.Default.Equals((method.ReducedFrom ?? method).ContainingType, extensions);
    }

    // Whether the call uses the batch only to add a statement: a method of the batch's own other than RunAsync.
    private static bool IsOnlyAdded(IOperation receiver, IInvocationOperation call, INamedTypeSymbol batch) {
        return ReferenceEquals(call.Instance, receiver) && call.TargetMethod.Name != RunMethod
               && SymbolEqualityComparer.Default.Equals(call.TargetMethod.ContainingType, batch);
    }

    private static IOperation ThroughConversions(IOperation value) {
        while (value.Parent is IConversionOperation or IParenthesizedOperation) value = value.Parent;
        return value;
    }
}
