using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Elarion.Generators;

/// <summary>
/// Warns when code that serves an HTTP request takes the handler the application resolves (<c>ELAUTH021</c>, spec 0088,
/// FR-021 and FR-022): such code is a caller's entry, and the handler's pipeline does not check who may call, so the
/// request reaches the handler unchecked. It names the way in to resolve instead.
/// </summary>
/// <remarks>
/// <para>
/// The handler the application resolves is <c>IHandlerSender</c>, <c>IHandler&lt;,&gt;</c> (and <c>IHandler&lt;&gt;</c>)
/// and <c>IStreamHandler&lt;,&gt;</c>. Code that serves a request takes one when:
/// </para>
/// <list type="bullet">
/// <item>a route handler delegate (the <c>Delegate</c> of <c>MapGet</c>, <c>MapPost</c>, <c>MapPut</c>, <c>MapDelete</c>,
/// <c>MapPatch</c>, <c>MapMethods</c>, <c>Map</c> and <c>MapFallback</c>), a lambda or a method group, has one as a
/// parameter;</item>
/// <item>a controller (a class deriving from <c>ControllerBase</c>, or marked <c>[Controller]</c> or
/// <c>[ApiController]</c>) has one as a parameter of a constructor or of a public method;</item>
/// <item>a middleware (a class implementing <c>IMiddleware</c>, or a class whose public constructor takes a
/// <c>RequestDelegate</c> and whose public <c>Invoke</c> or <c>InvokeAsync</c> takes an <c>HttpContext</c> first) has one
/// as a parameter of a constructor or of <c>Invoke</c>/<c>InvokeAsync</c>;</item>
/// <item>any code resolves one from the request's services: a call of <c>GetService</c>, <c>GetRequiredService</c>,
/// <c>GetServices</c>, <c>GetKeyedService</c>, <c>GetRequiredKeyedService</c> or <c>GetKeyedServices</c>, generic or with
/// a <c>typeof</c>, whose
/// receiver is the <c>HttpContext.RequestServices</c> property itself, which covers the delegate of a delegate route
/// (<c>RequestDelegate</c>), an inline middleware (<c>app.Use</c>), a controller and a filter.</item>
/// </list>
/// <para>
/// It does not follow the request's services once they are stored: a provider read from
/// <c>HttpContext.RequestServices</c> into a local, a field or a parameter, and resolved from there, is not seen, and nor
/// is a handler resolved by a service the request code calls. Code the framework generates is not analysed. A handler,
/// a job, an event consumer, an actor, a hosted service and a seed (and required data or a code migration) are not
/// request code, and nothing in them is reported (FR-022). Code that acts for the application, not for the caller,
/// suppresses the warning with a reason.
/// </para>
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class HandlerInRequestCodeAnalyzer : DiagnosticAnalyzer {
    private static readonly DiagnosticDescriptor HandlerInRequestCodeDescriptor = new(
        "ELAUTH021",
        "Code that serves a request takes the handler, not the way in",
        "{0} takes {1}, which the application resolves, so who may call is not checked: code that serves a request is a "
        + "caller's entry. Resolve the way in instead: IOperationSender in place of IHandlerSender, IOperation<,> in "
        + "place of IHandler<,>, IStreamOperation<,> in place of IStreamHandler<,>. Where this code acts for the "
        + "application and not for its caller, suppress ELAUTH021 with a reason.",
        "Elarion.Abstractions.Authorization",
        DiagnosticSeverity.Warning,
        true);

    private static readonly ImmutableArray<DiagnosticDescriptor> SupportedDiagnosticsArray =
        ImmutableArray.Create(HandlerInRequestCodeDescriptor);

    private static readonly ImmutableHashSet<string> MapMethodNames = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "MapGet", "MapPost", "MapPut", "MapDelete", "MapPatch", "MapMethods", "Map", "MapFallback");

    private static readonly ImmutableHashSet<string> ResolveMethodNames = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "GetService", "GetRequiredService", "GetServices", "GetKeyedService", "GetRequiredKeyedService",
        "GetKeyedServices");

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => SupportedDiagnosticsArray;

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context) {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(start => {
            if (Symbols.Create(start.Compilation) is not { } symbols)
                return;

            start.RegisterOperationAction(operation => AnalyzeInvocation(operation, symbols), OperationKind.Invocation);
            start.RegisterSymbolAction(symbol => AnalyzeType(symbol, symbols), SymbolKind.NamedType);
        });
    }

    private static void AnalyzeInvocation(OperationAnalysisContext context, Symbols symbols) {
        var invocation = (IInvocationOperation)context.Operation;
        if (IsExcluded(context.ContainingSymbol.ContainingType, symbols))
            return;

        var method = invocation.TargetMethod;
        if (ResolveMethodNames.Contains(method.Name)) {
            AnalyzeResolution(context, invocation, symbols);
            return;
        }

        if (MapMethodNames.Contains(method.Name) && IsRouteBuilderExtension(method, symbols))
            AnalyzeRouteHandler(context, invocation, symbols);
    }

    // A route handler delegate: a lambda, or a method group, passed as the Delegate of a Map* call.
    private static void AnalyzeRouteHandler(OperationAnalysisContext context, IInvocationOperation invocation,
        Symbols symbols) {
        foreach (var argument in invocation.Arguments) {
            if (!SymbolEqualityComparer.Default.Equals(argument.Parameter?.Type, symbols.Delegate))
                continue;

            var value = Unwrap(argument.Value);
            var target = value switch {
                IAnonymousFunctionOperation lambda => lambda.Symbol,
                IDelegateCreationOperation { Target: IAnonymousFunctionOperation lambda } => lambda.Symbol,
                IDelegateCreationOperation { Target: IMethodReferenceOperation reference } => reference.Method,
                IMethodReferenceOperation reference => reference.Method,
                _ => null
            };
            if (target is null)
                continue;

            var isLambda = value is IAnonymousFunctionOperation or IDelegateCreationOperation
                { Target: IAnonymousFunctionOperation };
            foreach (var parameter in target.Parameters) {
                if (!IsHandlerType(parameter.Type, symbols))
                    continue;

                var location = isLambda && parameter.Locations.FirstOrDefault() is { IsInSource: true } own
                    ? own
                    : argument.Syntax.GetLocation();
                context.ReportDiagnostic(Diagnostic.Create(HandlerInRequestCodeDescriptor, location,
                    "The route handler delegate", Display(parameter.Type)));
            }
        }
    }

    // A resolution whose receiver is the HttpContext.RequestServices property itself.
    private static void AnalyzeResolution(OperationAnalysisContext context, IInvocationOperation invocation,
        Symbols symbols) {
        var receiver = invocation.TargetMethod.IsExtensionMethod && invocation.Arguments.Length > 0
            ? invocation.Arguments[0].Value
            : invocation.Instance;
        if (Unwrap(receiver) is not IPropertyReferenceOperation { Property.Name: "RequestServices" } property
            || !InheritsFrom(property.Property.ContainingType, symbols.HttpContext))
            return;

        ITypeSymbol? resolved = null;
        if (invocation.TargetMethod.TypeArguments.Length == 1)
            resolved = invocation.TargetMethod.TypeArguments[0];
        else
            foreach (var argument in invocation.Arguments)
                if (Unwrap(argument.Value) is ITypeOfOperation typeOf) {
                    resolved = typeOf.TypeOperand;
                    break;
                }

        if (resolved is null || !IsHandlerType(resolved, symbols))
            return;

        context.ReportDiagnostic(Diagnostic.Create(HandlerInRequestCodeDescriptor, invocation.Syntax.GetLocation(),
            "Code that serves a request, resolving from HttpContext.RequestServices,", Display(resolved)));
    }

    private static void AnalyzeType(SymbolAnalysisContext context, Symbols symbols) {
        var type = (INamedTypeSymbol)context.Symbol;
        if (type.TypeKind != TypeKind.Class || IsExcluded(type, symbols))
            return;

        if (IsController(type, symbols)) {
            foreach (var member in type.GetMembers()) {
                if (member is not IMethodSymbol method)
                    continue;

                if (method.MethodKind == MethodKind.Constructor
                    || (method.MethodKind == MethodKind.Ordinary && method.DeclaredAccessibility == Accessibility.Public
                                                                && !method.IsStatic))
                    ReportParameters(context, method, $"The controller '{type.Name}'", symbols);
            }

            return;
        }

        if (!IsMiddleware(type, symbols))
            return;

        foreach (var member in type.GetMembers()) {
            if (member is IMethodSymbol method && (method.MethodKind == MethodKind.Constructor
                                                   || method.Name is "Invoke" or "InvokeAsync"))
                ReportParameters(context, method, $"The middleware '{type.Name}'", symbols);
        }
    }

    private static void ReportParameters(SymbolAnalysisContext context, IMethodSymbol method, string what,
        Symbols symbols) {
        foreach (var parameter in method.Parameters)
            if (IsHandlerType(parameter.Type, symbols)
                && parameter.Locations.FirstOrDefault() is { IsInSource: true } location)
                context.ReportDiagnostic(Diagnostic.Create(HandlerInRequestCodeDescriptor, location, what,
                    Display(parameter.Type)));
    }

    private static bool IsController(INamedTypeSymbol type, Symbols symbols) {
        if (symbols.ControllerBase is { } controllerBase && InheritsFrom(type, controllerBase))
            return true;

        foreach (var attribute in type.GetAttributes())
            if (attribute.AttributeClass is { } attributeClass
                && (SymbolEqualityComparer.Default.Equals(attributeClass, symbols.ControllerAttribute)
                    || SymbolEqualityComparer.Default.Equals(attributeClass, symbols.ApiControllerAttribute)))
                return true;

        return false;
    }

    // IMiddleware, or the convention: a public constructor that takes the next RequestDelegate and a public
    // Invoke/InvokeAsync whose first parameter is the HttpContext.
    private static bool IsMiddleware(INamedTypeSymbol type, Symbols symbols) {
        if (symbols.Middleware is { } middleware && Implements(type, middleware))
            return true;

        if (symbols.RequestDelegate is not { } requestDelegate)
            return false;

        var takesNext = false;
        var invokes = false;
        foreach (var member in type.GetMembers()) {
            if (member is not IMethodSymbol { DeclaredAccessibility: Accessibility.Public } method)
                continue;

            if (method.MethodKind == MethodKind.Constructor)
                takesNext |= method.Parameters.Any(parameter =>
                    SymbolEqualityComparer.Default.Equals(parameter.Type, requestDelegate));
            else if (method.Name is "Invoke" or "InvokeAsync" && method.Parameters.Length > 0)
                invokes |= InheritsFrom(method.Parameters[0].Type, symbols.HttpContext);
        }

        return takesNext && invokes;
    }

    // A handler, a job, an event consumer, an actor, a hosted service, a seed: not request code (FR-022).
    private static bool IsExcluded(INamedTypeSymbol? type, Symbols symbols) {
        for (; type is not null; type = type.ContainingType) {
            foreach (var contract in type.AllInterfaces) {
                var definition = contract.OriginalDefinition;
                if (IsHandlerDefinition(definition, symbols)
                    || SymbolEqualityComparer.Default.Equals(definition, symbols.HostedService)
                    || SymbolEqualityComparer.Default.Equals(definition, symbols.SeedData)
                    || SymbolEqualityComparer.Default.Equals(definition, symbols.RequiredData)
                    || SymbolEqualityComparer.Default.Equals(definition, symbols.CodeMigration))
                    return true;
            }

            foreach (var attribute in type.GetAttributes())
                if (attribute.AttributeClass is { } attributeClass
                    && (SymbolEqualityComparer.Default.Equals(attributeClass, symbols.ActorAttribute)
                        || SymbolEqualityComparer.Default.Equals(attributeClass, symbols.ConsumeEventAttribute)))
                    return true;

            foreach (var member in type.GetMembers())
                if (member is IMethodSymbol method)
                    foreach (var attribute in method.GetAttributes())
                        if (SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, symbols.ConsumeEventAttribute))
                            return true;
        }

        return false;
    }

    private static bool IsHandlerType(ITypeSymbol type, Symbols symbols) {
        if (type is not INamedTypeSymbol named)
            return false;

        return SymbolEqualityComparer.Default.Equals(named, symbols.HandlerSender)
               || IsHandlerDefinition(named.OriginalDefinition, symbols);
    }

    private static bool IsHandlerDefinition(INamedTypeSymbol definition, Symbols symbols) {
        return SymbolEqualityComparer.Default.Equals(definition, symbols.Handler)
               || SymbolEqualityComparer.Default.Equals(definition, symbols.CommandHandler)
               || SymbolEqualityComparer.Default.Equals(definition, symbols.StreamHandler);
    }

    private static bool IsRouteBuilderExtension(IMethodSymbol method, Symbols symbols) {
        return method.IsExtensionMethod
               && method.ContainingType.ContainingNamespace?.ToDisplayString() == "Microsoft.AspNetCore.Builder"
               && method.Parameters.Any(parameter =>
                   SymbolEqualityComparer.Default.Equals(parameter.Type, symbols.Delegate));
    }

    private static bool InheritsFrom(ITypeSymbol? type, INamedTypeSymbol baseType) {
        for (var current = type; current is not null; current = current.BaseType)
            if (SymbolEqualityComparer.Default.Equals(current, baseType))
                return true;

        return false;
    }

    private static bool Implements(INamedTypeSymbol type, INamedTypeSymbol contract) {
        foreach (var candidate in type.AllInterfaces)
            if (SymbolEqualityComparer.Default.Equals(candidate, contract))
                return true;

        return false;
    }

    private static IOperation? Unwrap(IOperation? operation) {
        while (operation is IConversionOperation conversion)
            operation = conversion.Operand;

        return operation;
    }

    private static string Display(ITypeSymbol type) {
        return type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
    }

    private sealed class Symbols {
        public INamedTypeSymbol HandlerSender { get; init; } = null!;
        public INamedTypeSymbol Handler { get; init; } = null!;
        public INamedTypeSymbol? CommandHandler { get; init; }
        public INamedTypeSymbol StreamHandler { get; init; } = null!;
        public INamedTypeSymbol HttpContext { get; init; } = null!;
        public INamedTypeSymbol Delegate { get; init; } = null!;
        public INamedTypeSymbol? RequestDelegate { get; init; }
        public INamedTypeSymbol? Middleware { get; init; }
        public INamedTypeSymbol? ControllerBase { get; init; }
        public INamedTypeSymbol? ControllerAttribute { get; init; }
        public INamedTypeSymbol? ApiControllerAttribute { get; init; }
        public INamedTypeSymbol? HostedService { get; init; }
        public INamedTypeSymbol? SeedData { get; init; }
        public INamedTypeSymbol? RequiredData { get; init; }
        public INamedTypeSymbol? CodeMigration { get; init; }
        public INamedTypeSymbol? ActorAttribute { get; init; }
        public INamedTypeSymbol? ConsumeEventAttribute { get; init; }

        // Null in a compilation without the handler contracts or without ASP.NET Core: there is nothing to report.
        public static Symbols? Create(Compilation compilation) {
            if (compilation.GetTypeByMetadataName("Elarion.Abstractions.IHandlerSender") is not { } sender
                || compilation.GetTypeByMetadataName("Elarion.Abstractions.IHandler`2") is not { } handler
                || compilation.GetTypeByMetadataName("Elarion.Abstractions.IStreamHandler`2") is not { } stream
                || compilation.GetTypeByMetadataName("Microsoft.AspNetCore.Http.HttpContext") is not { } httpContext
                || compilation.GetTypeByMetadataName("System.Delegate") is not { } @delegate)
                return null;

            return new Symbols {
                HandlerSender = sender,
                Handler = handler,
                CommandHandler = compilation.GetTypeByMetadataName("Elarion.Abstractions.IHandler`1"),
                StreamHandler = stream,
                HttpContext = httpContext,
                Delegate = @delegate,
                RequestDelegate = compilation.GetTypeByMetadataName("Microsoft.AspNetCore.Http.RequestDelegate"),
                Middleware = compilation.GetTypeByMetadataName("Microsoft.AspNetCore.Http.IMiddleware"),
                ControllerBase = compilation.GetTypeByMetadataName("Microsoft.AspNetCore.Mvc.ControllerBase"),
                ControllerAttribute = compilation.GetTypeByMetadataName("Microsoft.AspNetCore.Mvc.ControllerAttribute"),
                ApiControllerAttribute =
                    compilation.GetTypeByMetadataName("Microsoft.AspNetCore.Mvc.ApiControllerAttribute"),
                HostedService = compilation.GetTypeByMetadataName("Microsoft.Extensions.Hosting.IHostedService"),
                SeedData = compilation.GetTypeByMetadataName("Elarion.Migrations.ISeedData"),
                RequiredData = compilation.GetTypeByMetadataName("Elarion.Migrations.IRequiredData"),
                CodeMigration = compilation.GetTypeByMetadataName("Elarion.Migrations.ICodeMigration"),
                ActorAttribute = compilation.GetTypeByMetadataName("Elarion.Actors.ActorAttribute"),
                ConsumeEventAttribute =
                    compilation.GetTypeByMetadataName("Elarion.Abstractions.Messaging.ConsumeEventAttribute")
            };
        }
    }
}
