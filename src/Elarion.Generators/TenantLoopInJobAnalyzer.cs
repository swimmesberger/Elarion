using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Elarion.Generators;

/// <summary>
/// Warns when a handler with <c>[Job]</c> loops over the tenants with <c>ITenantLoop.ForEachTenantAsync</c>
/// (<c>ELTEN003</c>, spec 0070, FR-014), at the call: a job that dies in the loop starts it again from the first tenant,
/// so the work of the tenants it had done is done again, while <c>ITenantJobs.EnqueueInEachAsync</c> gives each tenant a
/// job of its own, once.
/// </summary>
/// <remarks>
/// The loop is still right in a job that only reads, or that builds one result over all tenants; such a call suppresses
/// the warning with a reason. Only a call in the class that declares <c>[Job]</c>, or in a class nested in it, is seen: a
/// loop in a service the handler calls is not. The analyzer does nothing in a compilation that does not reference
/// <c>Elarion.Sql.Tenancy</c>.
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class TenantLoopInJobAnalyzer : DiagnosticAnalyzer {
    private const string TenantLoopMetadataName = "Elarion.Sql.Tenancy.ITenantLoop";
    private const string ForEachTenantMethodName = "ForEachTenantAsync";

    private static readonly DiagnosticDescriptor LoopInJobDescriptor = new(
        "ELTEN003",
        "A job loops over the tenants",
        "The job '{0}' loops over the tenants with ITenantLoop.ForEachTenantAsync: when it dies in the loop, its next "
        + "attempt starts again from the first tenant and repeats the work of the tenants it had done. Hand the work out "
        + "with ITenantJobs.EnqueueInEachAsync, which gives each tenant a job of its own once. The loop is still right in a "
        + "job that only reads, or that builds one result over all tenants; suppress ELTEN003 there with a reason.",
        "Elarion.Generators",
        DiagnosticSeverity.Warning,
        true);

    private static readonly ImmutableArray<DiagnosticDescriptor> SupportedDiagnosticsArray =
        ImmutableArray.Create(LoopInJobDescriptor);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => SupportedDiagnosticsArray;

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context) {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(start => {
            if (start.Compilation.GetTypeByMetadataName(TenantLoopMetadataName) is not { } loop
                || start.Compilation.GetTypeByMetadataName(HandlerRegistrationGenerator.JobAttributeMetadataName) is not
                    { } job)
                return;

            start.RegisterOperationAction(operation => Analyze(operation, loop, job), OperationKind.Invocation);
        });
    }

    private static void Analyze(OperationAnalysisContext context, INamedTypeSymbol loop, INamedTypeSymbol job) {
        var invocation = (IInvocationOperation)context.Operation;
        var method = invocation.TargetMethod;
        if (method.Name != ForEachTenantMethodName || !IsLoop(method.ContainingType, loop))
            return;

        for (var type = context.ContainingSymbol.ContainingType; type is not null; type = type.ContainingType) {
            if (!HasJob(type, job))
                continue;

            context.ReportDiagnostic(Diagnostic.Create(LoopInJobDescriptor, invocation.Syntax.GetLocation(), type.Name));
            return;
        }
    }

    // ITenantLoop itself, or a class that implements it.
    private static bool IsLoop(INamedTypeSymbol? type, INamedTypeSymbol loop) {
        if (type is null)
            return false;

        if (SymbolEqualityComparer.Default.Equals(type, loop))
            return true;

        foreach (var contract in type.AllInterfaces)
            if (SymbolEqualityComparer.Default.Equals(contract, loop))
                return true;

        return false;
    }

    private static bool HasJob(INamedTypeSymbol type, INamedTypeSymbol job) {
        foreach (var attribute in type.GetAttributes())
            if (SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, job))
                return true;

        return false;
    }
}
