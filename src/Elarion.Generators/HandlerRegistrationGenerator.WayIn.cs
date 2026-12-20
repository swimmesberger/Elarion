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
    /// Reports <c>ELAUTH019</c> for a handler that is no operation and carries or inherits a statement about its callers,
    /// a job's handler included: a job's handler that callers may reach is an operation as well (ADR-0245, point 9).
    /// </summary>
    internal static void CheckCallerStatements(
        INamedTypeSymbol classSymbol,
        Location? location,
        string handlerFqn,
        Action<DiagnosticInfo> report) {
        if (OperationDefaults.IsOperation(classSymbol))
            return;

        if (OperationDefaults.CallerStatement(classSymbol) is { } statement)
            report(DiagnosticInfo.Create(CallerStatementWithoutOperationDescriptor, location, handlerFqn, statement));
    }

    internal static readonly DiagnosticDescriptor RecordRuleOnAnonymousOperationDescriptor = new(
        "ELAUTH020",
        "A record rule contradicts an operation that admits everyone",
        "Operation '{0}' carries [AllowAnonymous] and [RequireResource]; a record rule is checked against the user of the "
        + "scope and answers unauthorized without one, so it cannot hold on an operation that admits everyone; remove "
        + "[AllowAnonymous] so the operation requires a user, or check the record in the handler and remove "
        + "[RequireResource]",
        "Elarion.Abstractions.Authorization",
        DiagnosticSeverity.Error,
        true);

    /// <summary>
    /// Reports <c>ELAUTH020</c> for an operation that carries or inherits both <c>[AllowAnonymous]</c> and
    /// <c>[RequireResource]</c> (spec 0086, FR-040). An anonymous operation gets no authorization decorator, so the record
    /// rule would never be checked; checking it would turn "everyone" into "signed-in owners". On a handler that is no
    /// operation <c>[AllowAnonymous]</c> is already <c>ELAUTH019</c>. The diagnostic sits on the <c>[RequireResource]</c>
    /// or <c>[AllowAnonymous]</c> the handler declares itself, else on the handler.
    /// </summary>
    internal static void CheckAnonymousRecordRule(
        INamedTypeSymbol classSymbol,
        Location? location,
        string handlerFqn,
        Action<DiagnosticInfo> report) {
        if (!OperationDefaults.IsOperation(classSymbol) || !OperationDefaults.IsAnonymous(classSymbol))
            return;

        AttributeData? resource = null;
        for (var current = classSymbol; current is not null && resource is null; current = current.BaseType)
            foreach (var attribute in current.GetAttributes())
                if (attribute.AttributeClass?.ToDisplayString() == RequireResourceAttributeMetadataName) {
                    resource = attribute;
                    break;
                }

        if (resource is null)
            return;

        var own = classSymbol.GetAttributes();
        var declared = own.FirstOrDefault(static attribute =>
                           attribute.AttributeClass?.ToDisplayString() == RequireResourceAttributeMetadataName)
                       ?? own.FirstOrDefault(static attribute =>
                           attribute.AttributeClass?.ToDisplayString() == OperationDefaults.AllowAnonymousAttribute);
        report(DiagnosticInfo.Create(
            RecordRuleOnAnonymousOperationDescriptor,
            declared?.ApplicationSyntaxReference?.GetSyntax().GetLocation() ?? location,
            handlerFqn));
    }
}
