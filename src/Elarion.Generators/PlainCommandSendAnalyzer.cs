using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Elarion.Generators;

/// <summary>
/// ELREQ004: a command sent as one that answers nothing, through an overload that takes a plain <c>ICommand</c>
/// (<c>IHandlerSender.SendAsync(command)</c>, <c>IOperationSender.SendAsync(command)</c>,
/// <c>IWorkflowRun.StepAsync(name, command)</c>, the test scope's sends), while its handler answers a value.
/// </summary>
/// <remarks>
/// A plain <c>ICommand</c> does not say what its handler answers, so the call compiles, asks for a handler of
/// <c>Unit</c> and throws at run time. The handler is looked for in this compilation and in the assembly that declares the
/// command. One that lives elsewhere (behind a module's contract) is not seen; the exception of the send says the same. A
/// generic handler does not silence the check, unlike <c>ELWF013</c>: here a handler of the command was found, and most
/// generic ones are decorators.
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class PlainCommandSendAnalyzer : DiagnosticAnalyzer {
    private const string CommandMetadataName = "Elarion.Abstractions.ICommand";
    private const string UnitMetadataName = "Elarion.Abstractions.Results.Unit";
    private const string ResultMetadataName = "Elarion.Abstractions.Result`1";

    // The types whose overloads constrained to ICommand send the command as one that answers nothing. Another method with
    // that constraint, such as IJobs.EnqueueAsync, takes a command whatever its handler answers.
    private static readonly string[] SenderMetadataNames = [
        "Elarion.Abstractions.IHandlerSender",
        "Elarion.Abstractions.IOperationSender",
        "Elarion.Abstractions.Workflows.IWorkflowRun",
        "Elarion.Testing.Sql.ElarionTestScope"
    ];

    private static readonly DiagnosticDescriptor AnswersAValue = new(
        "ELREQ004",
        "A command whose handler answers a value is sent as one that answers nothing",
        "'{0}' is sent as a command that answers nothing, but its handler answers '{1}', so the send finds no handler and "
        + "throws at run time. Declare the response on the command with 'ICommand<{2}, …>', or name both type arguments "
        + "of the call.",
        "Elarion.Abstractions.Requests",
        DiagnosticSeverity.Warning,
        true);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = ImmutableArray.Create(AnswersAValue);

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context) {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(static start => {
            var compilation = start.Compilation;
            if (compilation.GetTypeByMetadataName(CommandMetadataName) is not { } command
                || compilation.GetTypeByMetadataName(UnitMetadataName) is not { } unit
                || compilation.GetTypeByMetadataName(ResultMetadataName) is not { } result)
                return;

            var senders = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            foreach (var name in SenderMetadataNames)
                if (compilation.GetTypeByMetadataName(name) is { } sender)
                    senders.Add(sender);

            // Read once per assembly, and only once a plain send is seen.
            var handlers = new ConcurrentDictionary<IAssemblySymbol, HandlerIndex>(SymbolEqualityComparer.Default);
            start.RegisterOperationAction(
                operation => Analyze(operation, senders, command, unit, result,
                    assembly => handlers.GetOrAdd(assembly, declared => HandlerIndex.Find(compilation, declared))),
                OperationKind.Invocation);
        });
    }

    private static void Analyze(OperationAnalysisContext context, HashSet<ISymbol> senders, INamedTypeSymbol command,
        INamedTypeSymbol unit, INamedTypeSymbol result, System.Func<IAssemblySymbol, HandlerIndex> handlersOf) {
        var invocation = (IInvocationOperation)context.Operation;
        var method = invocation.TargetMethod;
        if (!method.IsGenericMethod || !senders.Contains(method.ContainingType)) return;

        var parameters = method.OriginalDefinition.TypeParameters;
        for (var i = 0; i < parameters.Length; i++) {
            if (!parameters[i].ConstraintTypes.Contains(command, SymbolEqualityComparer.Default)) continue;
            if (method.TypeArguments[i] is not INamedTypeSymbol sent) continue;

            var here = handlersOf(context.Compilation.Assembly);
            var there = handlersOf(sent.ContainingAssembly);
            var responses = here.ResponsesOf(sent).AddRange(there.ResponsesOf(sent));
            if (responses.IsEmpty || responses.Any(response => AnswersNothing(response, unit, result))) continue;

            context.ReportDiagnostic(Diagnostic.Create(AnswersAValue, invocation.Syntax.GetLocation(),
                sent.ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat),
                responses[0].ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                sent.Name));
        }
    }

    // A result with declared errors is registered as Result<T> as well (ADR-0170), so a send finds it by its success type.
    private static bool AnswersNothing(ITypeSymbol response, INamedTypeSymbol unit, INamedTypeSymbol result) {
        return response is INamedTypeSymbol { IsGenericType: true } named
               && (SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, result) || ErrorUnionShape.IsErrorUnion(named))
               && SymbolEqualityComparer.Default.Equals(named.TypeArguments[0], unit);
    }
}
