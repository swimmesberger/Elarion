using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Elarion.Generators;

/// <summary>
/// Reports an enqueue of a command whose handler in the same compilation declares no <c>[Job]</c> (<c>ELJOB004</c>,
/// ADR-0221), at the call, so the mistake shows where it is made and not when the job would have run.
/// </summary>
/// <remarks>
/// The analyzer judges a call of <c>IJobs.EnqueueAsync&lt;TCommand&gt;</c> only when <c>TCommand</c> is a concrete type
/// declared in this compilation and a handler of it is declared here too. A type parameter, a command of another
/// assembly, and a command whose handler lives elsewhere are left to the run-time check, which throws and names the
/// command (spec 0068, FR-006). The handlers are found once per compilation, the first time an enqueue is seen.
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class JobEnqueueAnalyzer : DiagnosticAnalyzer {
    private const string JobsMetadataName = "Elarion.Abstractions.Jobs.IJobs";
    private const string EnqueueMethodName = "EnqueueAsync";

    private static readonly DiagnosticDescriptor EnqueueWithoutJobDescriptor = new(
        "ELJOB004",
        "The enqueued command's handler is no job",
        "The command '{0}' is enqueued, but its handler '{1}' declares no [Job], so no worker could run it; add "
        + "[Job(\"name\")] to the handler",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    private static readonly ImmutableArray<DiagnosticDescriptor> SupportedDiagnosticsArray =
        ImmutableArray.Create(EnqueueWithoutJobDescriptor);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => SupportedDiagnosticsArray;

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context) {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(start => {
            if (start.Compilation.GetTypeByMetadataName(JobsMetadataName) is not { } jobs)
                return;

            var handlers = new Lazy<ConcurrentDictionary<ITypeSymbol, Handlers>>(
                () => FindHandlers(start.Compilation.Assembly), isThreadSafe: true);
            start.RegisterOperationAction(
                operation => Analyze(operation, jobs, start.Compilation.Assembly, handlers),
                OperationKind.Invocation);
        });
    }

    private static void Analyze(
        OperationAnalysisContext context,
        INamedTypeSymbol jobs,
        IAssemblySymbol assembly,
        Lazy<ConcurrentDictionary<ITypeSymbol, Handlers>> handlers) {
        var invocation = (IInvocationOperation)context.Operation;
        var method = invocation.TargetMethod;
        if (method.Name != EnqueueMethodName || method.TypeArguments.Length != 1 || !IsJobs(method.ContainingType, jobs))
            return;

        if (method.TypeArguments[0] is not INamedTypeSymbol command
            || !SymbolEqualityComparer.Default.Equals(command.ContainingAssembly, assembly))
            return;

        if (!handlers.Value.TryGetValue(command, out var found) || found.HasJob)
            return;

        context.ReportDiagnostic(Diagnostic.Create(
            EnqueueWithoutJobDescriptor,
            invocation.Syntax.GetLocation(),
            command.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat),
            found.First));
    }

    // IJobs itself, or a class that implements it (a call on the concrete store, or on a test double).
    private static bool IsJobs(INamedTypeSymbol? type, INamedTypeSymbol jobs) {
        if (type is null)
            return false;

        if (SymbolEqualityComparer.Default.Equals(type, jobs))
            return true;

        foreach (var contract in type.AllInterfaces)
            if (SymbolEqualityComparer.Default.Equals(contract, jobs))
                return true;

        return false;
    }

    // The handlers declared in this compilation, by request type: whether one of them declares [Job], and the first's name.
    private static ConcurrentDictionary<ITypeSymbol, Handlers> FindHandlers(IAssemblySymbol assembly) {
        var result = new ConcurrentDictionary<ITypeSymbol, Handlers>(SymbolEqualityComparer.Default);
        Walk(assembly.GlobalNamespace, result);
        return result;
    }

    private static void Walk(INamespaceOrTypeSymbol container, ConcurrentDictionary<ITypeSymbol, Handlers> result) {
        foreach (var member in container.GetMembers()) {
            if (member is INamespaceSymbol @namespace) {
                Walk(@namespace, result);
                continue;
            }

            if (member is not INamedTypeSymbol type)
                continue;

            if (type.TypeKind == TypeKind.Class && !type.IsAbstract && !type.IsGenericType
                && HandlerShape.FindHandlerInterface(type) is { } handler) {
                var hasJob = type.GetAttributes().Any(static attribute =>
                    attribute.AttributeClass?.ToDisplayString() == HandlerRegistrationGenerator.JobAttributeMetadataName);
                result.AddOrUpdate(
                    handler.TypeArguments[0],
                    _ => new Handlers(hasJob, type.Name),
                    (_, existing) => existing with { HasJob = existing.HasJob || hasJob });
            }

            Walk(type, result);
        }
    }

    private sealed record Handlers(bool HasJob, string First);
}
