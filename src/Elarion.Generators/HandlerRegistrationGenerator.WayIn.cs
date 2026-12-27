using Microsoft.CodeAnalysis;

namespace Elarion.Generators;

// A handler without [Operation] has no way in (ADR-0245, ADR-0246): it has no permission and is registered as a handler
// only, and a statement about its callers — a route, an MCP tool, a requirement of who may call, [AllowAnonymous] — is
// the build error ELAUTH019, since it would be a way in without a permission. The stream registration reports the same.
// An event consumer is never an operation (ELAUTH022): many consumers share one event type, so none has a way in.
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

    /// <summary>
    /// Reports <c>ELAUTH010</c> for every <c>[RequirePermission]</c> an operation carries or inherits whose arguments
    /// cannot be read. The pipeline reads the attribute at run time and enforces it all the same, but the permission
    /// would be missing from the catalog, and the requirement from the exported schema, without a word.
    /// </summary>
    internal static void CheckRequirePermissions(
        INamedTypeSymbol classSymbol,
        Location? location,
        string handlerFqn,
        Compilation compilation,
        Action<DiagnosticInfo> report) {
        if (!OperationDefaults.IsOperation(classSymbol))
            return;

        foreach (var attribute in EnumerateInheritedAttributes(classSymbol))
            if (attribute.AttributeClass?.ToDisplayString() == RequirePermissionAttributeMetadataName
                && MemberPermissionDiscovery.ReadArguments(attribute, compilation) is null)
                report(DiagnosticInfo.Create(
                    MemberPermissionDiscovery.ArgumentUnreadable,
                    attribute.ApplicationSyntaxReference?.GetSyntax().GetLocation() ?? location,
                    handlerFqn,
                    "[RequirePermission]"));
    }

    internal static readonly DiagnosticDescriptor ResourceRuleOnAnonymousOperationDescriptor = new(
        "ELAUTH020",
        "A resource rule contradicts an operation that admits everyone",
        "Operation '{0}' carries [AllowAnonymous] and [RequireResource]; a resource rule is checked against the user of "
        + "the scope and answers unauthorized without one, so it cannot hold on an operation that admits everyone; "
        + "remove [AllowAnonymous] so the operation requires a user, or check the record in the handler and remove "
        + "[RequireResource]",
        "Elarion.Abstractions.Authorization",
        DiagnosticSeverity.Error,
        true);

    /// <summary>
    /// Reports <c>ELAUTH020</c> for an operation that carries or inherits both <c>[AllowAnonymous]</c> and
    /// <c>[RequireResource]</c> (spec 0086, FR-040). An anonymous operation gets no authorization decorator, so the
    /// resource rule would never be checked; checking it would turn "everyone" into "signed-in owners". On a handler that is no
    /// operation <c>[AllowAnonymous]</c> is already <c>ELAUTH019</c>. The diagnostic sits on the <c>[RequireResource]</c>
    /// or <c>[AllowAnonymous]</c> the handler declares itself, else on the handler.
    /// </summary>
    internal static void CheckAnonymousResourceRule(
        INamedTypeSymbol classSymbol,
        Location? location,
        string handlerFqn,
        Action<DiagnosticInfo> report) {
        if (!OperationDefaults.IsOperation(classSymbol) || !OperationDefaults.IsAnonymous(classSymbol))
            return;

        if (OperationDefaults.FirstInherited(classSymbol, RequireResourceAttributeMetadataName) is null)
            return;

        var own = classSymbol.GetAttributes();
        var declared = own.FirstOrDefault(static attribute =>
                           attribute.AttributeClass?.ToDisplayString() == RequireResourceAttributeMetadataName)
                       ?? own.FirstOrDefault(static attribute =>
                           attribute.AttributeClass?.ToDisplayString() == OperationDefaults.AllowAnonymousAttribute);
        report(DiagnosticInfo.Create(
            ResourceRuleOnAnonymousOperationDescriptor,
            declared?.ApplicationSyntaxReference?.GetSyntax().GetLocation() ?? location,
            handlerFqn));
    }

    internal static readonly DiagnosticDescriptor OperationOnEventConsumerDescriptor = new(
        "ELAUTH022",
        "An event consumer cannot be an operation",
        "Event consumer '{0}' carries [Operation], but an event consumer has no way in: many consumers share one event "
        + "type, so a caller cannot reach one of them by the event; remove [Operation], and to let callers run the same "
        + "work write an operation of its own, with a request of its own, that the consumer sends through IHandlerSender",
        "Elarion.Abstractions.Authorization",
        DiagnosticSeverity.Error,
        true);

    /// <summary>
    /// Reports <c>ELAUTH022</c> for a handler-form event consumer that carries <c>[Operation]</c> (spec 0088, FR-035): a
    /// transport and <c>IOperationSender</c> resolve the way in by the request type, and many consumers share one event
    /// type, so no way in can be registered for one of them. The diagnostic sits on the <c>[Operation]</c>.
    /// </summary>
    /// <returns>Whether the diagnostic was reported, so the consumer is registered as no operation.</returns>
    internal static bool CheckOperationOnEventConsumer(
        INamedTypeSymbol classSymbol,
        bool isEventConsumer,
        Location? location,
        string handlerFqn,
        Action<DiagnosticInfo> report) {
        if (!isEventConsumer || !OperationDefaults.IsOperation(classSymbol))
            return false;

        var operation = classSymbol.GetAttributes().FirstOrDefault(static attribute =>
            attribute.AttributeClass?.ToDisplayString() == OperationDefaults.OperationAttribute);
        report(DiagnosticInfo.Create(
            OperationOnEventConsumerDescriptor,
            operation?.ApplicationSyntaxReference?.GetSyntax().GetLocation() ?? location,
            handlerFqn));
        return true;
    }
}
