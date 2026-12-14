using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Elarion.Generators;

/// <summary>
/// ELRPC034: code names <c>IHandler&lt;TRequest, X&gt;</c> for a request whose handler answers another result, where
/// one of the two is a result with declared errors (<c>Result&lt;T, TError1, …&gt;</c>).
/// </summary>
/// <remarks>
/// <para>
/// A handler with declared errors is registered under its own result, and under <c>Result&lt;T&gt;</c> for the
/// transports (ADR-0210). A caller that injects it with the errors the handler used to declare still compiles, and its
/// <c>switch</c> is exhaustive over that older result, so neither the compiler nor ELRPC032 says anything; resolving
/// the handler then fails at run time. This analyzer reports it where the type is named, which is what makes a
/// handler's new error visible to a caller that resolves the handler directly.
/// </para>
/// <para>
/// The handler of a request is the class the request is nested in, in whichever assembly, or else the one class of
/// this compilation that implements <c>IHandler&lt;TRequest, …&gt;</c> for a request declared here. A request that
/// has no handler by these rules, or several (an event with its consumers), is not checked.
/// </para>
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class HandlerResultAnalyzer : DiagnosticAnalyzer {
    /// <summary>The diagnostic id.</summary>
    public const string DiagnosticId = "ELRPC034";

    private const string HandlerInterfaceMetadataName = "Elarion.Abstractions.IHandler`2";

    private static readonly DiagnosticDescriptor WrongResult = new(
        DiagnosticId,
        "Handler is resolved under a result it does not answer",
        "'{0}' answers '{1}' with '{2}', so 'IHandler<{1}, {3}>' is not registered and resolving it fails at run time; "
        + "name {4}",
        "Elarion.Operations",
        DiagnosticSeverity.Error,
        true,
        "A handler is registered under the result it returns and, when that result declares errors, under Result<T> "
        + "as well. Naming it with other declared errors compiles, and a switch over that result is exhaustive, but "
        + "no such service exists. This is how a caller that resolves a handler directly learns that the handler "
        + "gained or lost a declared error.");

    private static readonly ImmutableArray<DiagnosticDescriptor> SupportedDiagnosticsArray = ImmutableArray.Create(WrongResult);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => SupportedDiagnosticsArray;

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context) {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(static start => {
            if (start.Compilation.GetTypeByMetadataName(HandlerInterfaceMetadataName) is not { } handlerInterface)
                return;

            // Built on the first name that needs it, and at most once: most compilations name no handler this way.
            var compilation = start.Compilation;
            var handlers = new Lazy<Dictionary<ITypeSymbol, Answer?>>(
                () => HandlersOf(compilation.Assembly.GlobalNamespace, handlerInterface));
            start.RegisterSyntaxNodeAction(
                node => Analyze(node, handlerInterface, handlers), SyntaxKind.GenericName);
        });
    }

    // The handler of a request and the result it answers with.
    private readonly record struct Answer(INamedTypeSymbol Handler, ITypeSymbol Response);

    private static void Analyze(
        SyntaxNodeAnalysisContext context, INamedTypeSymbol handlerInterface, Lazy<Dictionary<ITypeSymbol, Answer?>> handlers) {
        var name = (GenericNameSyntax)context.Node;
        if (name.Identifier.ValueText != "IHandler" || name.TypeArgumentList.Arguments.Count != 2)
            return;

        // A base list declares an implementation, which is the handler itself or a stand-in for it, not a caller.
        if (name.IsPartOfStructuredTrivia() || name.FirstAncestorOrSelf<BaseTypeSyntax>() is not null)
            return;

        if (context.SemanticModel.GetSymbolInfo(name, context.CancellationToken).Symbol is not INamedTypeSymbol named
            || named.IsUnboundGenericType
            || !SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, handlerInterface)
            || named.TypeArguments[0] is not INamedTypeSymbol request
            || named.TypeArguments[1] is not INamedTypeSymbol asked)
            return;

        if (HandlerOf(request, handlerInterface, context.Compilation, handlers) is not { } answer)
            return;

        // Only a result with declared errors has two registrations and cases a caller can get wrong.
        var answered = answer.Response;
        if (!ErrorUnionShape.IsErrorUnion(answered) && !ErrorUnionShape.IsErrorUnion(asked))
            return;

        var transport = ErrorUnionShape.TransportResponse(answered, context.Compilation);
        if (SymbolEqualityComparer.Default.Equals(asked, answered) || SymbolEqualityComparer.Default.Equals(asked, transport))
            return;

        // Names a nested request with its handler (GetOrder.Query), which is how it is written.
        var format = SymbolDisplayFormat.CSharpShortErrorMessageFormat;
        var requestName = request.ToDisplayString(format);
        var registered = $"'IHandler<{requestName}, {answered.ToDisplayString(format)}>'";
        if (!SymbolEqualityComparer.Default.Equals(answered, transport))
            registered += $", or 'IHandler<{requestName}, {transport.ToDisplayString(format)}>' to read a failure as an AppError";

        context.ReportDiagnostic(Diagnostic.Create(
            WrongResult, name.GetLocation(),
            answer.Handler.ToDisplayString(format), requestName, answered.ToDisplayString(format),
            asked.ToDisplayString(format), registered));
    }

    private static Answer? HandlerOf(
        INamedTypeSymbol request, INamedTypeSymbol handlerInterface, Compilation compilation,
        Lazy<Dictionary<ITypeSymbol, Answer?>> handlers) {
        // The idiom: the request is nested in its handler. True in a referenced assembly as much as in this one.
        for (var container = request.ContainingType; container is not null; container = container.ContainingType)
            if (IsHandlerClass(container) && ResponseFor(container, request, handlerInterface) is { } response)
                return new Answer(container, response);

        return SymbolEqualityComparer.Default.Equals(request.ContainingAssembly, compilation.Assembly)
               && handlers.Value.TryGetValue(request, out var answer)
            ? answer
            : null;
    }

    // Every request of this compilation with the handler that answers it; null for a request with several.
    private static Dictionary<ITypeSymbol, Answer?> HandlersOf(INamespaceSymbol root, INamedTypeSymbol handlerInterface) {
        var handlers = new Dictionary<ITypeSymbol, Answer?>(SymbolEqualityComparer.Default);
        var pending = new Stack<INamespaceOrTypeSymbol>();
        pending.Push(root);
        while (pending.Count > 0) {
            var current = pending.Pop();
            foreach (var member in current.GetMembers())
                if (member is INamespaceOrTypeSymbol nested)
                    pending.Push(nested);

            if (current is not INamedTypeSymbol type || !IsHandlerClass(type))
                continue;

            foreach (var implemented in type.AllInterfaces)
                if (SymbolEqualityComparer.Default.Equals(implemented.OriginalDefinition, handlerInterface)) {
                    var request = implemented.TypeArguments[0];
                    handlers[request] = handlers.ContainsKey(request)
                        ? null
                        : new Answer(type, implemented.TypeArguments[1]);
                }
        }

        return handlers;
    }

    // What the registration generator registers: a concrete class that is not generic (HandlerCandidates).
    private static bool IsHandlerClass(INamedTypeSymbol type) {
        return type is { TypeKind: TypeKind.Class, IsAbstract: false, IsGenericType: false };
    }

    private static ITypeSymbol? ResponseFor(INamedTypeSymbol handler, ITypeSymbol request, INamedTypeSymbol handlerInterface) {
        foreach (var implemented in handler.AllInterfaces)
            if (SymbolEqualityComparer.Default.Equals(implemented.OriginalDefinition, handlerInterface)
                && SymbolEqualityComparer.Default.Equals(implemented.TypeArguments[0], request))
                return implemented.TypeArguments[1];

        return null;
    }
}
