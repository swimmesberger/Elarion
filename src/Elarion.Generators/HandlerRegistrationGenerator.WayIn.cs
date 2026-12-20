using Microsoft.CodeAnalysis;

namespace Elarion.Generators;

// A handler without [Operation] is no way in (ADR-0245): it has no permission, its guard refuses it outside an application
// call, and a statement about its callers — a route, an MCP tool, a requirement of who may call, [AllowAnonymous] — is
// the build error ELAUTH019, since it would be a way in without a permission. The stream registration reports the same.
public sealed partial class HandlerRegistrationGenerator {
    internal static readonly DiagnosticDescriptor CallerStatementWithoutOperationDescriptor = new(
        "ELAUTH019",
        "A statement about callers needs an operation",
        "Handler '{0}' carries {1}, which concerns the callers of an operation, but it is no operation; add [Operation] "
        + "to let callers reach it, or remove {1}",
        "Elarion.Abstractions.Authorization",
        DiagnosticSeverity.Error,
        true);

    /// <summary>
    /// Reports <c>ELAUTH019</c> for a handler that is no operation and carries or inherits a statement about its callers.
    /// A requirement on a job's handler is <c>ELJOB005</c>'s, so it is not reported twice.
    /// </summary>
    internal static void CheckCallerStatements(
        INamedTypeSymbol classSymbol,
        Location? location,
        string handlerFqn,
        Action<DiagnosticInfo> report) {
        if (OperationDefaults.IsOperation(classSymbol))
            return;

        if (OperationDefaults.CallerStatement(classSymbol, skipRequirements: OperationDefaults.IsJob(classSymbol)) is
            { } statement)
            report(DiagnosticInfo.Create(CallerStatementWithoutOperationDescriptor, location, handlerFqn, statement));
    }
}
