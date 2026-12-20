using Microsoft.CodeAnalysis;

namespace Elarion.Generators;

/// <summary>
/// Whether a handler is an operation (spec 0086, FR-001), and the defaults an operation takes from its name (ADR-0141),
/// decided in one place for every generator and analyzer that needs them: the handler registration (which attaches the
/// authorization decorator or the guard of a handler that is no operation, and passes the implicit permission), the
/// stream registration, the client metadata of the schema, the error contracts, and the permission catalog and manifest.
/// Keeping the rule here means the permission a pipeline enforces is the permission the catalog lists and the schema
/// exports, and that a handler without <c>[Operation]</c> has none of them (ADR-0245).
/// </summary>
internal static class OperationDefaults {
    public const string AllowAnonymousAttribute = "Elarion.Abstractions.Authorization.AllowAnonymousAttribute";
    public const string RequireAuthenticatedAttribute = "Elarion.Abstractions.Authorization.RequireAuthenticatedAttribute";
    /// <summary>The metadata name of <c>[Operation]</c>, the one declaration that lets a caller reach a handler.</summary>
    public const string OperationAttribute = RpcMethodEmission.OperationAttributeMetadataName;

    private const string JobAttribute = "Elarion.Abstractions.Jobs.JobAttribute";
    private const string QueryMarker = "Elarion.Abstractions.IQuery";
    private const string DomainEventMarker = "Elarion.Abstractions.Messaging.IDomainEvent";
    private const string IntegrationEventMarker = "Elarion.Abstractions.Messaging.IIntegrationEvent";

    /// <summary>
    /// The attributes that state who may call an operation. Any one of them replaces the operation's implicit permission;
    /// <c>[RequireResource]</c> does not, since it says which record, not who.
    /// </summary>
    private static readonly HashSet<string> CallerRequirementAttributes = new(StringComparer.Ordinal) {
        "Elarion.Abstractions.Authorization.RequirePermissionAttribute",
        "Elarion.Abstractions.Authorization.RequirePermissionForAttribute",
        "Elarion.Abstractions.Authorization.RequireRoleAttribute",
        "Elarion.Abstractions.Authorization.RequireClaimAttribute",
        "Elarion.Abstractions.Authorization.RequirePolicyAttribute",
        RequireAuthenticatedAttribute
    };

    /// <summary>
    /// The attributes that make a statement about the callers of a handler, or offer it to them (ADR-0245, point 3). On a
    /// handler without <c>[Operation]</c> each one is the build error <c>ELAUTH019</c>; <c>[RequireResource]</c> and
    /// <c>[HandlerScope]</c> are about the handler's code and are not among them.
    /// </summary>
    private static readonly string[] CallerStatementAttributes = [
        HttpEndpointEmission.HttpEndpointAttributeMetadataName,
        RpcMethodEmission.McpToolAttributeMetadataName,
        "Elarion.Abstractions.Authorization.RequirePermissionAttribute",
        "Elarion.Abstractions.Authorization.RequirePermissionForAttribute",
        "Elarion.Abstractions.Authorization.RequireRoleAttribute",
        "Elarion.Abstractions.Authorization.RequireClaimAttribute",
        "Elarion.Abstractions.Authorization.RequirePolicyAttribute",
        RequireAuthenticatedAttribute,
        AllowAnonymousAttribute
    ];

    /// <summary>The kind of an operation, by its request: a query reads, anything else writes.</summary>
    public enum Kind {
        Query,
        Command
    }

    /// <summary>
    /// The prefix of an operation name up to its last dot, the operation's resource (ADR-0124); <see langword="null"/>
    /// for a name without a dot.
    /// </summary>
    public static string? Resource(string operationName) {
        var dot = operationName.LastIndexOf('.');
        return dot > 0 ? operationName.Substring(0, dot) : null;
    }

    /// <summary>The part of an operation name after its last dot (the whole name without a dot).</summary>
    public static string Verb(string operationName) {
        var dot = operationName.LastIndexOf('.');
        return dot >= 0 ? operationName.Substring(dot + 1) : operationName;
    }

    /// <summary>
    /// The name an operation has: an explicit <c>[Operation("…")]</c> verbatim, else the inferred operation, prefixed with
    /// the camel-cased owning module (<c>invoicing.createInvoice</c>) — the RPC map's rule, so the permission, the audit
    /// action and the wire name agree. A handler without <c>[Operation]</c> gets the name it would have.
    /// </summary>
    public static string OperationName(INamedTypeSymbol type, string? moduleName) {
        var explicitName = ExplicitName(type);
        if (explicitName is not null)
            return explicitName;

        var operation = RpcMethodEmission.InferOperationName(type.Name);
        return moduleName is null ? operation : $"{RpcMethodEmission.CamelCaseModule(moduleName)}.{operation}";
    }

    /// <summary>The explicit <c>[Operation("…")]</c> name, or <see langword="null"/>.</summary>
    public static string? ExplicitName(INamedTypeSymbol type) {
        foreach (var attribute in type.GetAttributes()) {
            if (attribute.AttributeClass?.ToDisplayString() != RpcMethodEmission.OperationAttributeMetadataName)
                continue;

            return attribute.ConstructorArguments.Length > 0 &&
                   attribute.ConstructorArguments[0].Value is string { Length: > 0 } name
                ? name
                : null;
        }

        return null;
    }

    /// <summary>Whether the handler or a base type carries <c>[AllowAnonymous]</c>.</summary>
    public static bool IsAnonymous(INamedTypeSymbol type) {
        return HasInherited(type, static name => name == AllowAnonymousAttribute);
    }

    /// <summary>
    /// Whether the handler or stream handler is an operation: it carries <c>[Operation]</c> itself (spec 0086, FR-001).
    /// The attribute is read where it is declared, as the registration of the transports that route by name reads it, so
    /// a derived handler is an operation only when it says so. A handler that is no operation has no permission, no
    /// catalog entry, no schema entry and no client function, and its guard refuses it outside an application call.
    /// </summary>
    public static bool IsOperation(INamedTypeSymbol type) {
        foreach (var attribute in type.GetAttributes())
            if (attribute.AttributeClass?.ToDisplayString() == OperationAttribute)
                return true;

        return false;
    }

    /// <summary>
    /// The first attribute of <see cref="CallerStatementAttributes"/> the handler carries or inherits, as
    /// <c>[Name]</c>, or <see langword="null"/>. <paramref name="skipRequirements"/> leaves out the requirements of who
    /// may call, which a job's handler reports as <c>ELJOB005</c>.
    /// </summary>
    public static string? CallerStatement(INamedTypeSymbol type, bool skipRequirements = false) {
        for (var current = type; current is not null; current = current.BaseType)
            foreach (var attribute in current.GetAttributes()) {
                if (attribute.AttributeClass is not { } attributeClass)
                    continue;

                var name = attributeClass.ToDisplayString();
                if (Array.IndexOf(CallerStatementAttributes, name) < 0)
                    continue;
                if (skipRequirements && CallerRequirementAttributes.Contains(name))
                    continue;

                return "[" + (attributeClass.Name.EndsWith("Attribute", StringComparison.Ordinal)
                    ? attributeClass.Name.Substring(0, attributeClass.Name.Length - "Attribute".Length)
                    : attributeClass.Name) + "]";
            }

        return null;
    }

    /// <summary>Whether the handler itself carries <c>[Job]</c> (the attribute is not inherited).</summary>
    public static bool IsJob(INamedTypeSymbol type) {
        foreach (var attribute in type.GetAttributes())
            if (attribute.AttributeClass?.ToDisplayString() == JobAttribute)
                return true;

        return false;
    }

    /// <summary>Whether the handler or a base type declares who may call it (see <see cref="CallerRequirementAttributes"/>).</summary>
    public static bool DeclaresCallerRequirement(INamedTypeSymbol type) {
        return HasInherited(type, static name => CallerRequirementAttributes.Contains(name));
    }

    /// <summary>Whether the request is an event, so the handler is an event consumer acting for the application.</summary>
    public static bool IsEventConsumer(ITypeSymbol requestType) {
        return Implements(requestType, DomainEventMarker) || Implements(requestType, IntegrationEventMarker);
    }

    /// <summary>The kind of the operation whose request is <paramref name="requestType"/>.</summary>
    public static Kind KindOf(ITypeSymbol requestType) {
        return Implements(requestType, QueryMarker) ? Kind.Query : Kind.Command;
    }

    /// <summary>Whether a unary handler's response can carry a refusal (<c>IResultFailureFactory&lt;TResponse&gt;</c>).</summary>
    public static bool CanRefuse(ITypeSymbol responseType, Compilation compilation) {
        return HandlerRegistrationGenerator.ResponseSupportsFailure(responseType, compilation);
    }

    /// <summary>
    /// Whether the handler takes the implicit requirement: an authenticated caller who holds the permission named like
    /// the operation. Only an operation does (ADR-0245): a handler that is no operation has no permission anywhere. An
    /// operation does unless it is anonymous, declares who may call it, or cannot refuse a call (a response that is not a
    /// <c>Result</c>, which is the build error <c>ELRPC002</c>).
    /// </summary>
    public static bool TakesImplicitRequirement(INamedTypeSymbol type, ITypeSymbol requestType, bool canRefuse) {
        return canRefuse && IsOperation(type) && !IsAnonymous(type) && !DeclaresCallerRequirement(type);
    }

    private static bool HasInherited(INamedTypeSymbol type, Func<string, bool> match) {
        for (var current = type; current is not null; current = current.BaseType)
            foreach (var attribute in current.GetAttributes())
                if (attribute.AttributeClass?.ToDisplayString() is { } name && match(name))
                    return true;

        return false;
    }

    private static bool Implements(ITypeSymbol type, string interfaceDisplay) {
        if (type.ToDisplayString() == interfaceDisplay)
            return true;

        foreach (var iface in type.AllInterfaces)
            if (iface.ToDisplayString() == interfaceDisplay)
                return true;

        return false;
    }
}
