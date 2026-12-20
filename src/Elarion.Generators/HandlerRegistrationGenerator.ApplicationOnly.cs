using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Elarion.Generators;

// Application-only handlers: [ApplicationOnly], or a job's handler ([Job]). Such a handler has no implicit permission,
// so it is in no catalog, and the ApplicationOnlyDecorator refuses it outside an application call. The build refuses
// what would contradict that: a transport that offers it to callers (ELAUTH017), and a declaration about callers, an
// event, a stream or a response that cannot carry the refusal (ELAUTH018).
public sealed partial class HandlerRegistrationGenerator {
    internal static readonly DiagnosticDescriptor ApplicationOnlyOfferedDescriptor = new(
        "ELAUTH017",
        "An application-only handler is offered to callers",
        "Handler '{0}' is application-only ({1}), but {2} offers it to callers outside the application; remove {2}, or "
        + "give the callers an operation of their own that sends it in process",
        "Elarion.Abstractions.Authorization",
        DiagnosticSeverity.Error,
        true);

    internal static readonly DiagnosticDescriptor ApplicationOnlyCannotBeUsedDescriptor = new(
        "ELAUTH018",
        "An application-only handler cannot be used",
        "Handler '{0}' is application-only ({1}), but {2}",
        "Elarion.Abstractions.Authorization",
        DiagnosticSeverity.Error,
        true);

    private const string HttpEndpointAttributeName = HttpEndpointEmission.HttpEndpointAttributeMetadataName;

    // The value of OperationTransports.All; an [Operation] without Transports offers the handler on every named transport.
    private const int AllTransports = 1 | 2 | 4 | 8;

    /// <summary>
    /// Whether the handler is application-only, and the diagnostics of what contradicts it. A job's requirement is
    /// ELJOB005's and a job of an event ELJOB003's, so neither is reported twice.
    /// </summary>
    private static bool CheckApplicationOnly(
        ClassDeclarationSyntax classDecl,
        INamedTypeSymbol classSymbol,
        ITypeSymbol responseType,
        Compilation compilation,
        bool isEventConsumer,
        string handlerFqn,
        ImmutableArray<DiagnosticInfo>.Builder diagnostics) {
        if (!OperationDefaults.IsApplicationOnly(classSymbol))
            return false;

        var isJob = OperationDefaults.IsJob(classSymbol);
        var why = ApplicationOnlyReason(classSymbol);
        var location = classDecl.Identifier.GetLocation();

        foreach (var attribute in classSymbol.GetAttributes()) {
            var name = attribute.AttributeClass?.ToDisplayString();
            string? offeredBy = null;
            if (name == RpcMethodEmission.OperationAttributeMetadataName && OperationTransportsOf(attribute) != 0)
                offeredBy = "[Operation]";
            else if (name == HttpEndpointAttributeName)
                offeredBy = "[HttpEndpoint]";

            if (offeredBy is not null)
                diagnostics.Add(DiagnosticInfo.Create(
                    ApplicationOnlyOfferedDescriptor,
                    attribute.ApplicationSyntaxReference?.GetSyntax().GetLocation() ?? location,
                    handlerFqn, why, offeredBy));
        }

        if (OperationDefaults.IsAnonymous(classSymbol))
            diagnostics.Add(DiagnosticInfo.Create(
                ApplicationOnlyCannotBeUsedDescriptor, location, handlerFqn, why,
                "it is [AllowAnonymous], which opens it to every caller; remove [AllowAnonymous]"));
        else if (!isJob && DeclaredRequirement(classSymbol) is { } requirement)
            diagnostics.Add(DiagnosticInfo.Create(
                ApplicationOnlyCannotBeUsedDescriptor, location, handlerFqn, why,
                $"it declares {requirement}, which no caller from outside the application is ever checked against; "
                + $"remove {requirement}"));

        // A job on an event's handler is ELJOB003's.
        if (isEventConsumer && !isJob)
            diagnostics.Add(DiagnosticInfo.Create(
                ApplicationOnlyCannotBeUsedDescriptor, location, handlerFqn, why,
                "it consumes an event, which already runs on behalf of the application; remove [ApplicationOnly]"));
        else if (!isEventConsumer && !ResponseSupportsFailure(responseType, compilation))
            diagnostics.Add(DiagnosticInfo.Create(
                ApplicationOnlyCannotBeUsedDescriptor, location, handlerFqn, why,
                $"its response '{responseType.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat)}' cannot "
                + "carry the refusal of a call from outside the application; answer a Result"));

        return true;
    }

    /// <summary>What makes the handler application-only, as the diagnostics name it.</summary>
    internal static string ApplicationOnlyReason(INamedTypeSymbol classSymbol) {
        return OperationDefaults.IsJob(classSymbol) ? "[Job]: the job worker runs it" : "[ApplicationOnly]";
    }

    private static int OperationTransportsOf(AttributeData attribute) {
        foreach (var named in attribute.NamedArguments)
            if (named.Key == "Transports" && named.Value.Value is int transports)
                return transports;

        return AllTransports;
    }
}
