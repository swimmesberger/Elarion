using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Elarion.Generators;

/// <summary>
/// Reports, at the place it is written, what in a workflow method would break the replay of a run (spec 0083, FR-035 to
/// FR-038, ADR-0241): a value a replay would not get again (<c>ELWF007</c>), an await of something that is not the run
/// (<c>ELWF008</c>), two steps of one name (<c>ELWF009</c>), a step of a constant name inside a loop (<c>ELWF010</c>), a
/// step name the run refuses (<c>ELWF011</c>), a step, wait or delay inside <c>using</c>, <c>try … finally</c> or
/// <c>lock</c> (<c>ELWF012</c>), and a step whose request has no handler (<c>ELWF013</c>).
/// </summary>
/// <remarks>
/// <para>
/// <b>What is looked at.</b> The <c>RunAsync</c> that a class or struct implementing <c>IWorkflow&lt;TInput&gt;</c>
/// declares, everything inside it (local functions and lambdas included), and the methods of the same type that it calls
/// or names, from there on: a helper of the workflow class is part of its method. A method of another type is not looked
/// into, and neither is the code a handler, a service or a delegate runs; an extension method whose <c>this</c> is the
/// <c>IWorkflowRun</c> counts as the run's own. The analysis registers per type, so a keystroke re-reads only the
/// workflow it touches.
/// </para>
/// <para>
/// <b>Choices.</b> Two steps of one constant name are refused even on paths that exclude each other, since a name finds
/// a record whatever path asked for it. A seeded <c>new Random(seed)</c> is allowed, a generator kept in a field is not.
/// <c>try … catch</c> without <c>finally</c> is allowed: a suspension leaves the method without throwing, and a handler's
/// failure comes back as a result or ends the advance, so a <c>catch</c> neither runs on a suspension nor swallows a
/// retry. A call in a <c>finally</c> block itself is allowed: what follows it runs on the replay that passes it. An await of
/// <c>Task.WhenAll</c> over steps is refused, as every await that is not the run's: a run sends one step at a time.
/// </para>
/// <para>
/// <b>Handlers.</b> <c>ELWF013</c> judges only a request declared in this compilation: its handler is looked for among
/// the classes of this compilation, found once per compilation the first time such a step is seen. A request of another
/// assembly is not judged, since its handler usually lives in a module's implementation or part that this assembly does
/// not reference; nor is a request of a generic type, nor any request while this compilation declares a generic handler.
/// </para>
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class WorkflowMethodAnalyzer : DiagnosticAnalyzer {
    private const string RunMetadataName = "Elarion.Abstractions.Workflows.IWorkflowRun";
    private const string RunMethodName = "RunAsync";
    private const string StepMethodName = "StepAsync";
    private const string HandlerMetadataName = "Elarion.Abstractions.IHandler`2";

    // As IWorkflowRun.MaxStepNameLength.
    private const int MaxStepNameLength = 128;

    private const string Category = "Elarion.Generators";

    internal static readonly DiagnosticDescriptor NotReplayable = new(
        "ELWF007",
        "A workflow method reads a value a replay would not get again",
        "Workflow '{0}' {1}: a replay of the run would get another value and could take another path. {2}.",
        Category,
        DiagnosticSeverity.Error,
        true);

    internal static readonly DiagnosticDescriptor AwaitsOtherThanRun = new(
        "ELWF008",
        "A workflow method awaits something that is not its run",
        "Workflow '{0}' awaits {1}, which does not come from its IWorkflowRun: a replay does it again, and the run cannot "
        + "wait for it without holding its advance. {2}.",
        Category,
        DiagnosticSeverity.Error,
        true);

    internal static readonly DiagnosticDescriptor DuplicateStepName = new(
        "ELWF009",
        "Two steps of a workflow share a name",
        "Workflow '{0}' sends a second step named '{1}': a step is found by its name, so the run refuses the second "
        + "(workflow.step_repeated). Give each step a name of its own.",
        Category,
        DiagnosticSeverity.Error,
        true);

    internal static readonly DiagnosticDescriptor ConstantStepNameInLoop = new(
        "ELWF010",
        "A step with a constant name inside a loop",
        "Workflow '{0}' sends {1} inside a loop: the second pass would send a step of the same name, which the "
        + "run refuses (workflow.step_repeated). Build the name from the loop's variable, such as $\"charge:{{item.Id}}\".",
        Category,
        DiagnosticSeverity.Error,
        true);

    internal static readonly DiagnosticDescriptor InvalidStepName = new(
        "ELWF011",
        "A step's name cannot be used",
        "Workflow '{0}' sends a step named '{1}', which the run refuses: {2}",
        Category,
        DiagnosticSeverity.Error,
        true);

    internal static readonly DiagnosticDescriptor SuspendsInsideScope = new(
        "ELWF012",
        "A step, wait or delay inside using, try … finally or lock",
        "Workflow '{0}' calls {1} inside {2}: when the run is suspended there, its method is left where it stands, and {3}. "
        + "Move the call out, and do the work that needs it in a step's handler.",
        Category,
        DiagnosticSeverity.Error,
        true);

    internal static readonly DiagnosticDescriptor StepWithoutHandler = new(
        "ELWF013",
        "A step's request has no handler",
        "Workflow '{0}' sends '{1}' as {2}, but no handler of it is declared, so the step would fail when the run reaches "
        + "it. Declare a class that implements IHandler<{1}, …>.",
        Category,
        DiagnosticSeverity.Error,
        true);

    private static readonly ImmutableArray<DiagnosticDescriptor> SupportedDiagnosticsArray = ImmutableArray.Create(
        NotReplayable, AwaitsOtherThanRun, DuplicateStepName, ConstantStepNameInLoop, InvalidStepName,
        SuspendsInsideScope, StepWithoutHandler);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => SupportedDiagnosticsArray;

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context) {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(start => {
            var compilation = start.Compilation;
            if (compilation.GetTypeByMetadataName(WorkflowRegistrationGenerator.WorkflowInterfaceMetadataName) is not { } workflow
                || compilation.GetTypeByMetadataName(RunMetadataName) is not { } run)
                return;

            var known = new KnownTypes(compilation, run);
            var handlers = new Lazy<HandlerIndex>(() => HandlerIndex.Find(compilation), isThreadSafe: true);
            start.RegisterSymbolStartAction(symbolStart => StartType(symbolStart, workflow, known, handlers),
                SymbolKind.NamedType);
        });
    }

    private static void StartType(SymbolStartAnalysisContext context, INamedTypeSymbol workflow, KnownTypes known,
        Lazy<HandlerIndex> handlers) {
        var type = (INamedTypeSymbol)context.Symbol;
        if (type.TypeKind is not (TypeKind.Class or TypeKind.Struct)) return;

        var roots = RunMethods(type, workflow);
        if (roots.Count == 0) return;

        var facts = new ConcurrentDictionary<IMethodSymbol, MethodFacts>(SymbolEqualityComparer.Default);
        context.RegisterOperationBlockAction(block => {
            if (block.OwningSymbol is not IMethodSymbol method
                || !SymbolEqualityComparer.Default.Equals(method.ContainingType, type))
                return;

            facts[Normalize(method)] = Collect(block.OperationBlocks, method, type, known);
        });
        context.RegisterSymbolEndAction(end => Report(end, type, roots, facts, handlers));
    }

    // The RunAsync methods this type declares as the implementation of an IWorkflow<TInput>.
    private static List<IMethodSymbol> RunMethods(INamedTypeSymbol type, INamedTypeSymbol workflow) {
        var roots = new List<IMethodSymbol>();
        foreach (var contract in type.AllInterfaces) {
            if (!SymbolEqualityComparer.Default.Equals(contract.OriginalDefinition, workflow)) continue;

            foreach (var member in contract.GetMembers(RunMethodName))
                if (type.FindImplementationForInterfaceMember(member) is IMethodSymbol implementation
                    && SymbolEqualityComparer.Default.Equals(implementation.ContainingType, type)
                    && !roots.Contains(Normalize(implementation), SymbolEqualityComparer.Default))
                    roots.Add(Normalize(implementation));
        }

        return roots;
    }

    private static IMethodSymbol Normalize(IMethodSymbol method) {
        var original = method.OriginalDefinition;
        return original.PartialImplementationPart ?? original;
    }

    // ---- Collecting what one method of the workflow type does -------------------------------------------------------

    private static MethodFacts Collect(ImmutableArray<IOperation> blocks, IMethodSymbol method, INamedTypeSymbol type,
        KnownTypes known) {
        var facts = new MethodFacts();
        foreach (var block in blocks)
        foreach (var operation in block.DescendantsAndSelf()) {
            if (Nondeterminism(operation, known) is { } value)
                facts.Findings.Add(new Finding(NotReplayable, operation.Syntax.GetLocation(), value.What, value.Instead));

            switch (operation) {
                case IAwaitOperation awaitOperation when !ComesFromRun(awaitOperation.Operation, type, known):
                    facts.Findings.Add(new Finding(AwaitsOtherThanRun, awaitOperation.Syntax.GetLocation(),
                        Describe(awaitOperation.Operation), Instead(awaitOperation.Operation, known)));
                    break;
                case IUsingOperation { IsAsynchronous: true } usingOperation:
                    facts.Findings.Add(new Finding(AwaitsOtherThanRun, AwaitKeyword(usingOperation.Syntax),
                        "the disposal of an 'await using'", "Use the resource inside a step's handler"));
                    break;
                case IUsingDeclarationOperation { IsAsynchronous: true } declaration:
                    facts.Findings.Add(new Finding(AwaitsOtherThanRun, AwaitKeyword(declaration.Syntax),
                        "the disposal of an 'await using'", "Use the resource inside a step's handler"));
                    break;
                case IForEachLoopOperation { IsAsynchronous: true } loop:
                    facts.Findings.Add(new Finding(AwaitsOtherThanRun, AwaitKeyword(loop.Syntax),
                        "the items of an 'await foreach'", "Read the items in a step's handler, and answer them as its result"));
                    break;
                case IInvocationOperation invocation:
                    CollectInvocation(invocation, method, type, known, facts);
                    break;
                case IMethodReferenceOperation reference when IsOwnMethod(reference.Method, type):
                    facts.References.Add(Normalize(reference.Method));
                    break;
            }
        }

        return facts;
    }

    private static void CollectInvocation(IInvocationOperation invocation, IMethodSymbol method, INamedTypeSymbol type,
        KnownTypes known, MethodFacts facts) {
        var target = invocation.TargetMethod;
        var owner = OwnerUnit(invocation, method);
        if (known.IsRunMember(target)) {
            var (inLoop, scope) = Context(invocation);
            var site = new RunSite(owner, target.Name, invocation.Syntax.GetLocation(), inLoop, scope);
            if (target.Name == StepMethodName) {
                foreach (var argument in invocation.Arguments)
                    switch (argument.Parameter?.Name) {
                        case "name":
                            site.NameLocation = argument.Value.Syntax.GetLocation();
                            site.ConstantName = argument.Value.ConstantValue is { HasValue: true, Value: string name } ? name : null;
                            break;
                        // "command" for a step of a plain ICommand, whose overloads take no response type.
                        case "request" or "command" when target.TypeArguments.Length > 0:
                            site.Request = target.TypeArguments[0];
                            site.RequestLocation = argument.Value.Syntax.GetLocation();
                            break;
                        case "undo" when UndoType(target) is { } undo:
                            site.Undo = undo;
                            site.UndoLocation = argument.Value.Syntax.GetLocation();
                            break;
                    }

                site.IsStep = true;
            }

            facts.RunSites.Add(site);
            return;
        }

        if (target.MethodKind == MethodKind.LocalFunction || IsOwnMethod(target, type)) {
            var (inLoop, scope) = Context(invocation);
            var callee = Normalize(target);
            facts.Calls.Add(new UnitCall(owner, callee, invocation.Syntax.GetLocation(), inLoop, scope));
            if (target.MethodKind != MethodKind.LocalFunction) facts.References.Add(callee);
        }
    }

    // The undo's request type of a step: the type argument of TUndo, wherever the overload puts it.
    private static ITypeSymbol? UndoType(IMethodSymbol target) {
        var parameters = target.OriginalDefinition.TypeParameters;
        for (var index = 0; index < parameters.Length && index < target.TypeArguments.Length; index++)
            if (parameters[index].Name == "TUndo")
                return target.TypeArguments[index];

        return null;
    }

    private static bool IsOwnMethod(IMethodSymbol method, INamedTypeSymbol type) {
        return method.MethodKind is MethodKind.Ordinary
               && SymbolEqualityComparer.Default.Equals(method.ContainingType?.OriginalDefinition, type.OriginalDefinition)
               && !method.IsAbstract;
    }

    // The local function the operation is written in, or the method itself.
    private static IMethodSymbol OwnerUnit(IOperation operation, IMethodSymbol method) {
        for (var parent = operation.Parent; parent is not null; parent = parent.Parent)
            if (parent is ILocalFunctionOperation local)
                return Normalize(local.Symbol);

        return Normalize(method);
    }

    // Whether the operation runs more than once in a loop, and the using, try … finally or lock it runs inside; up to the
    // local function it is written in, whose own call sites are judged instead. A lambda is looked through: it runs where
    // the code around it hands it.
    private static (bool InLoop, ScopeKind? Scope) Context(IOperation operation) {
        var inLoop = false;
        ScopeKind? scope = null;
        var child = operation;
        for (var parent = operation.Parent; parent is not null; child = parent, parent = parent.Parent) {
            switch (parent) {
                case ILocalFunctionOperation:
                    return (inLoop, scope);
                case IForEachLoopOperation forEach when child != forEach.Collection:
                case IForLoopOperation forLoop when !forLoop.Before.Contains(child):
                case IWhileLoopOperation:
                    inLoop = true;
                    break;
                case IUsingOperation usingOperation when child == usingOperation.Body:
                    scope ??= ScopeKind.Using;
                    break;
                case ILockOperation lockOperation when child == lockOperation.Body:
                    scope ??= ScopeKind.Lock;
                    break;
                case ITryOperation { Finally: { } final } when child != final:
                    scope ??= ScopeKind.Finally;
                    break;
                case IBlockOperation block:
                    foreach (var statement in block.Operations) {
                        if (statement == child) break;
                        if (statement is IUsingDeclarationOperation) {
                            scope ??= ScopeKind.UsingDeclaration;
                            break;
                        }
                    }

                    break;
            }
        }

        return (inLoop, scope);
    }

    // ---- Values a replay would not get again (FR-035) ---------------------------------------------------------------

    private static (string What, string Instead)? Nondeterminism(IOperation operation, KnownTypes known) {
        switch (operation) {
            case IPropertyReferenceOperation { Property: var property }:
                var owner = property.ContainingType;
                if (owner is null) return null;

                if ((owner.SpecialType == SpecialType.System_DateTime && property.Name is "Now" or "UtcNow" or "Today")
                    || (Is(owner, known.DateTimeOffset) && property.Name is "Now" or "UtcNow")
                    || (Is(owner, known.Environment) && property.Name is "TickCount" or "TickCount64"))
                    return Clock(owner, property.Name);

                if (Is(owner, known.Random) && property.Name == "Shared")
                    return Randomness($"{owner.Name}.{property.Name}");

                return null;
            case IInvocationOperation invocation:
                return MethodNondeterminism(invocation.TargetMethod, invocation.Instance, known);
            case IMethodReferenceOperation reference:
                return MethodNondeterminism(reference.Method, reference.Instance, known);
            case IObjectCreationOperation { Type: INamedTypeSymbol created } creation:
                if (DerivesFrom(created, known.Random) && creation.Arguments.Length == 0)
                    return Randomness($"new {created.Name}()");
                if (Is(created, known.Stopwatch))
                    return Clock(created, "new");

                return null;
            default:
                return null;
        }
    }

    private static (string What, string Instead)? MethodNondeterminism(IMethodSymbol method, IOperation? instance,
        KnownTypes known) {
        var owner = method.ContainingType;
        if (owner is null) return null;

        if (Is(owner, known.Guid) && method.Name is "NewGuid" or "CreateVersion7")
            return ($"makes a new Guid ({owner.Name}.{method.Name})",
                "Make the id in a step's handler, so its answer is recorded, or derive it from the input or run.RunId");

        if (Is(owner, known.Stopwatch) && method.IsStatic)
            return Clock(owner, method.Name);

        if (DerivesFrom(owner, known.TimeProvider) && method.Name is "GetUtcNow" or "GetLocalNow" or "GetTimestamp" or "GetElapsedTime")
            return Clock(owner, method.Name);

        if (DerivesFrom(owner, known.RandomNumberGenerator))
            return Randomness($"{owner.Name}.{method.Name}");

        // A generator kept in a field or property: other advances moved its state. Random.Shared is reported at its read.
        if (DerivesFrom(owner, known.Random) && !method.IsStatic
                                             && instance is IFieldReferenceOperation or IPropertyReferenceOperation
                                             && instance is not IPropertyReferenceOperation { Property.Name: "Shared", Property.IsStatic: true })
            return Randomness($"a Random kept in '{Name(instance)}'");

        return null;
    }

    private static (string What, string Instead) Clock(INamedTypeSymbol owner, string member) {
        var display = member == "new" ? $"new {owner.Name}()" : $"{owner.Name}.{member}";
        return ($"reads the clock ({display})",
            "Decide on run.StartedAt, which is the same in every advance, or ask a step for the time, so its answer is recorded");
    }

    private static (string What, string Instead) Randomness(string display) {
        return ($"draws a random number ({display})",
            "Draw it in a step's handler, so its answer is recorded, or derive it from the input");
    }

    private static string Name(IOperation operation) {
        return operation switch {
            IFieldReferenceOperation field => field.Field.Name,
            IPropertyReferenceOperation property => property.Property.Name,
            _ => operation.Syntax.ToString()
        };
    }

    // ---- Awaits (FR-035) --------------------------------------------------------------------------------------------

    // An await of a call of the run, as it is or after ConfigureAwait; of a local function or a method of the workflow
    // type, which are looked into themselves; or of a choice between such calls.
    private static bool ComesFromRun(IOperation operand, INamedTypeSymbol type, KnownTypes known) {
        operand = Unwrap(operand);
        if (operand is IInvocationOperation { TargetMethod.Name: "ConfigureAwait", Instance: { } awaited }
            && known.IsTask(awaited.Type))
            operand = Unwrap(awaited);

        return operand switch {
            IInvocationOperation invocation => known.IsRunMember(invocation.TargetMethod)
                                               || invocation.TargetMethod.MethodKind == MethodKind.LocalFunction
                                               || IsOwnMethod(invocation.TargetMethod, type),
            IConditionalOperation { WhenFalse: { } whenFalse } conditional =>
                ComesFromRun(conditional.WhenTrue, type, known) && ComesFromRun(whenFalse, type, known),
            _ => false
        };
    }

    private static IOperation Unwrap(IOperation operation) {
        while (operation is IConversionOperation { IsImplicit: true } conversion)
            operation = conversion.Operand;

        return operation;
    }

    private static string Describe(IOperation operand) {
        operand = Unwrap(operand);
        if (operand is IInvocationOperation { TargetMethod.Name: "ConfigureAwait", Instance: { } awaited })
            operand = Unwrap(awaited);

        return operand switch {
            IInvocationOperation invocation => $"'{invocation.TargetMethod.ContainingType?.Name}.{invocation.TargetMethod.Name}'",
            ILocalReferenceOperation local => $"the task kept in '{local.Local.Name}'",
            _ => $"'{Shorten(operand.Syntax.ToString())}'"
        };
    }

    private static string Instead(IOperation operand, KnownTypes known) {
        operand = Unwrap(operand);
        if (operand is IInvocationOperation { TargetMethod.Name: "ConfigureAwait", Instance: { } awaited })
            operand = Unwrap(awaited);

        if (operand is IInvocationOperation { TargetMethod: var method } && known.IsTaskType(method.ContainingType))
            switch (method.Name) {
                case "Delay":
                    return "Wait with run.DelayAsync or run.DelayUntilAsync, which a replay waits for once";
                case "WhenAll" or "WhenAny" or "WhenEach":
                    return "A run sends one step at a time: await each run.StepAsync where it is called";
            }

        if (operand is ILocalReferenceOperation or IParameterReferenceOperation or IFieldReferenceOperation)
            return "Await the run's call where it is made, one step at a time";

        return "Send the work as a step (run.StepAsync), whose answer is recorded once";
    }

    private static string Shorten(string text) {
        text = text.Replace("\r", string.Empty).Replace("\n", " ");
        return text.Length <= 60 ? text : text.Substring(0, 57) + "...";
    }

    private static Location AwaitKeyword(SyntaxNode syntax) {
        var keyword = syntax switch {
            UsingStatementSyntax usingStatement => usingStatement.AwaitKeyword,
            LocalDeclarationStatementSyntax declaration => declaration.AwaitKeyword,
            CommonForEachStatementSyntax forEach => forEach.AwaitKeyword,
            _ => default
        };
        return keyword.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.AwaitKeyword) ? keyword.GetLocation() : syntax.GetLocation();
    }

    // ---- Reporting at the end of the type ---------------------------------------------------------------------------

    private static void Report(SymbolAnalysisContext context, INamedTypeSymbol type, List<IMethodSymbol> roots,
        ConcurrentDictionary<IMethodSymbol, MethodFacts> facts, Lazy<HandlerIndex> handlers) {
        var display = type.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
        var reached = Reached(roots, facts);
        if (reached.Count == 0) return;

        var sites = reached.SelectMany(method => facts[method].RunSites).ToList();
        var calls = reached.SelectMany(method => facts[method].Calls).ToList();
        var units = Summarize(sites, calls);

        foreach (var method in reached)
        foreach (var finding in facts[method].Findings)
            context.ReportDiagnostic(Diagnostic.Create(finding.Descriptor, finding.Location, display, finding.First, finding.Second));

        // Names (FR-036), in the order of the source, so the second of two is the one reported.
        var named = new Dictionary<string, Location>(StringComparer.Ordinal);
        foreach (var site in sites.Where(static s => s.IsStep).OrderBy(static s => s.Location.SourceTree?.FilePath, StringComparer.Ordinal)
                     .ThenBy(static s => s.Location.SourceSpan.Start)) {
            if (site.ConstantName is not { } name) continue;

            var at = site.NameLocation ?? site.Location;
            if (NameProblem(name) is { } problem) {
                context.ReportDiagnostic(Diagnostic.Create(InvalidStepName, at, display, name, problem));
                continue;
            }

            if (named.TryGetValue(name, out var first))
                context.ReportDiagnostic(Diagnostic.Create(DuplicateStepName, at, new[] { first }, display, name));
            else
                named[name] = at;

            if (site.InLoop)
                context.ReportDiagnostic(Diagnostic.Create(ConstantStepNameInLoop, at, display, $"the step '{name}'"));
        }

        foreach (var call in calls.Where(static c => c.InLoop))
            if (units.TryGetValue(call.Callee, out var unit) && unit.ConstantStep is { } step)
                context.ReportDiagnostic(Diagnostic.Create(ConstantStepNameInLoop, call.Location, display,
                    $"the step '{step}' through '{call.Callee.Name}'"));

        // Scopes that an abandoned method never leaves (FR-037).
        foreach (var site in sites.Where(static s => s.Scope is not null))
            context.ReportDiagnostic(Diagnostic.Create(SuspendsInsideScope, site.Location, display, $"run.{site.Member}",
                ScopeName(site.Scope!.Value), ScopeConsequence(site.Scope!.Value)));

        foreach (var call in calls.Where(static c => c.Scope is not null))
            if (units.TryGetValue(call.Callee, out var unit) && unit.HasRunCall)
                context.ReportDiagnostic(Diagnostic.Create(SuspendsInsideScope, call.Location, display,
                    $"'{call.Callee.Name}', which calls the run,", ScopeName(call.Scope!.Value), ScopeConsequence(call.Scope!.Value)));

        // Handlers (FR-038).
        foreach (var site in sites.Where(static s => s.IsStep)) {
            var stepName = site.ConstantName is { } constant ? $"the step '{constant}'" : "a step";
            if (site.Request is { } request && handlers.Value.Lacks(request, context.Compilation.Assembly))
                context.ReportDiagnostic(Diagnostic.Create(StepWithoutHandler, site.RequestLocation ?? site.Location, display,
                    request.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat), stepName));

            if (site.Undo is { } undo && handlers.Value.Lacks(undo, context.Compilation.Assembly))
                context.ReportDiagnostic(Diagnostic.Create(StepWithoutHandler, site.UndoLocation ?? site.Location, display,
                    undo.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat), $"the undo of {stepName}"));
        }
    }

    // The methods of the type that RunAsync reaches, by calls and method groups, RunAsync first.
    private static List<IMethodSymbol> Reached(List<IMethodSymbol> roots,
        ConcurrentDictionary<IMethodSymbol, MethodFacts> facts) {
        var reached = new List<IMethodSymbol>();
        var seen = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
        var pending = new Queue<IMethodSymbol>(roots);
        while (pending.Count > 0) {
            var method = pending.Dequeue();
            if (!seen.Add(method) || !facts.TryGetValue(method, out var found)) continue;

            reached.Add(method);
            foreach (var next in found.References)
                pending.Enqueue(next);
        }

        return reached;
    }

    // What each method and local function does, with what the ones it calls do: whether it calls the run, and the first
    // step of a constant name it sends.
    private static Dictionary<IMethodSymbol, UnitSummary> Summarize(List<RunSite> sites, List<UnitCall> calls) {
        var units = new Dictionary<IMethodSymbol, UnitSummary>(SymbolEqualityComparer.Default);
        UnitSummary Of(IMethodSymbol unit) {
            if (!units.TryGetValue(unit, out var summary)) units[unit] = summary = new UnitSummary();
            return summary;
        }

        foreach (var site in sites) {
            var summary = Of(site.Owner);
            summary.HasRunCall = true;
            if (site.IsStep && site.ConstantName is { } name) summary.ConstantStep ??= name;
        }

        foreach (var call in calls) Of(call.Owner);

        for (var changed = true; changed;) {
            changed = false;
            foreach (var call in calls) {
                if (!units.TryGetValue(call.Callee, out var callee)) continue;

                var caller = units[call.Owner];
                if (callee.HasRunCall && !caller.HasRunCall) {
                    caller.HasRunCall = true;
                    changed = true;
                }

                if (callee.ConstantStep is not null && caller.ConstantStep is null) {
                    caller.ConstantStep = callee.ConstantStep;
                    changed = true;
                }
            }
        }

        return units;
    }

    private static string? NameProblem(string name) {
        if (name.Length == 0) return "it is empty.";
        if (name.Length > MaxStepNameLength)
            return $"it has {name.Length} characters, more than the {MaxStepNameLength} a step name may have.";
        if (name[0] == '@') return "it starts with '@', which marks the records of waits, delays and undos.";

        return null;
    }

    private static string ScopeName(ScopeKind scope) {
        return scope switch {
            ScopeKind.Using => "a using statement",
            ScopeKind.UsingDeclaration => "the scope of a using declaration",
            ScopeKind.Finally => "a try block with a finally",
            _ => "a lock"
        };
    }

    private static string ScopeConsequence(ScopeKind scope) {
        return scope switch {
            ScopeKind.Using or ScopeKind.UsingDeclaration => "the resource is never disposed",
            ScopeKind.Finally => "the finally block never runs",
            _ => "the lock is never released"
        };
    }

    private static bool Is(ITypeSymbol? type, INamedTypeSymbol? known) {
        return known is not null && SymbolEqualityComparer.Default.Equals(type?.OriginalDefinition, known);
    }

    private static bool DerivesFrom(ITypeSymbol? type, INamedTypeSymbol? known) {
        if (known is null) return false;

        for (var current = type; current is not null; current = current.BaseType)
            if (SymbolEqualityComparer.Default.Equals(current.OriginalDefinition, known))
                return true;

        return false;
    }

    // ---- Models -----------------------------------------------------------------------------------------------------

    private enum ScopeKind {
        Using,
        UsingDeclaration,
        Finally,
        Lock
    }

    private sealed record Finding(DiagnosticDescriptor Descriptor, Location Location, string First, string Second);

    private sealed class MethodFacts {
        public List<Finding> Findings { get; } = [];
        public List<RunSite> RunSites { get; } = [];
        public List<UnitCall> Calls { get; } = [];
        public List<IMethodSymbol> References { get; } = [];
    }

    // A call of a member of the run.
    private sealed class RunSite(IMethodSymbol owner, string member, Location location, bool inLoop, ScopeKind? scope) {
        public IMethodSymbol Owner { get; } = owner;
        public string Member { get; } = member;
        public Location Location { get; } = location;
        public bool InLoop { get; } = inLoop;
        public ScopeKind? Scope { get; } = scope;
        public bool IsStep { get; set; }
        public string? ConstantName { get; set; }
        public Location? NameLocation { get; set; }
        public ITypeSymbol? Request { get; set; }
        public Location? RequestLocation { get; set; }
        public ITypeSymbol? Undo { get; set; }
        public Location? UndoLocation { get; set; }
    }

    // A call of a local function or of a method of the workflow type.
    private sealed record UnitCall(IMethodSymbol Owner, IMethodSymbol Callee, Location Location, bool InLoop, ScopeKind? Scope);

    private sealed class UnitSummary {
        public bool HasRunCall { get; set; }
        public string? ConstantStep { get; set; }
    }

    // The types the analysis matches by symbol, resolved once per compilation.
    private sealed class KnownTypes(Compilation compilation, INamedTypeSymbol run) {
        public INamedTypeSymbol Run { get; } = run;
        public INamedTypeSymbol? DateTimeOffset { get; } = compilation.GetTypeByMetadataName("System.DateTimeOffset");
        public INamedTypeSymbol? Environment { get; } = compilation.GetTypeByMetadataName("System.Environment");
        public INamedTypeSymbol? Random { get; } = compilation.GetTypeByMetadataName("System.Random");
        public INamedTypeSymbol? Guid { get; } = compilation.GetTypeByMetadataName("System.Guid");
        public INamedTypeSymbol? Stopwatch { get; } = compilation.GetTypeByMetadataName("System.Diagnostics.Stopwatch");
        public INamedTypeSymbol? TimeProvider { get; } = compilation.GetTypeByMetadataName("System.TimeProvider");

        public INamedTypeSymbol? RandomNumberGenerator { get; } =
            compilation.GetTypeByMetadataName("System.Security.Cryptography.RandomNumberGenerator");

        private readonly INamedTypeSymbol?[] _tasks = [
            compilation.GetTypeByMetadataName("System.Threading.Tasks.Task"),
            compilation.GetTypeByMetadataName("System.Threading.Tasks.Task`1"),
            compilation.GetTypeByMetadataName("System.Threading.Tasks.ValueTask"),
            compilation.GetTypeByMetadataName("System.Threading.Tasks.ValueTask`1")
        ];

        // A member of IWorkflowRun, of a type that implements it, or an extension method of it.
        public bool IsRunMember(IMethodSymbol method) {
            var owner = method.ReducedFrom is not null ? method.ReceiverType : method.ContainingType;
            if (method.ReducedFrom is null && method.IsExtensionMethod && method.Parameters.Length > 0)
                owner = method.Parameters[0].Type;

            if (owner is null) return false;
            if (SymbolEqualityComparer.Default.Equals(owner.OriginalDefinition, Run)) return true;

            foreach (var contract in owner.AllInterfaces)
                if (SymbolEqualityComparer.Default.Equals(contract, Run))
                    return true;

            return false;
        }

        public bool IsTask(ITypeSymbol? type) {
            return type is INamedTypeSymbol named && IsTaskType(named);
        }

        public bool IsTaskType(INamedTypeSymbol? type) {
            if (type is null) return false;

            foreach (var task in _tasks)
                if (task is not null && SymbolEqualityComparer.Default.Equals(type.OriginalDefinition, task))
                    return true;

            return false;
        }
    }

    // The request types of the handlers declared in this compilation (FR-038).
    private sealed class HandlerIndex(HashSet<ITypeSymbol> requests, bool hasGenericHandler) {
        // Whether a step of `request` has no handler the build can see: judged only for a non-generic class or struct
        // declared in this compilation, and only while no generic handler might take it.
        public bool Lacks(ITypeSymbol request, IAssemblySymbol assembly) {
            if (hasGenericHandler) return false;
            if (request is not INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Struct, IsAbstract: false, IsGenericType: false })
                return false;
            if (!SymbolEqualityComparer.Default.Equals(request.ContainingAssembly, assembly)) return false;

            return !requests.Contains(request);
        }

        public static HandlerIndex Find(Compilation compilation) {
            var requests = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
            var handler = compilation.GetTypeByMetadataName(HandlerMetadataName);
            var generic = false;
            if (handler is not null) Walk(compilation.Assembly.GlobalNamespace, handler, requests, ref generic);
            return new HandlerIndex(requests, generic);
        }

        private static void Walk(INamespaceOrTypeSymbol container, INamedTypeSymbol handler, HashSet<ITypeSymbol> requests,
            ref bool generic) {
            foreach (var member in container.GetMembers()) {
                if (member is INamespaceSymbol ns) {
                    Walk(ns, handler, requests, ref generic);
                    continue;
                }

                if (member is not INamedTypeSymbol type) continue;

                if (type.TypeKind == TypeKind.Class && !type.IsAbstract)
                    foreach (var contract in type.AllInterfaces) {
                        if (!SymbolEqualityComparer.Default.Equals(contract.OriginalDefinition, handler)) continue;

                        var request = contract.TypeArguments[0];
                        if (type.IsGenericType || request is ITypeParameterSymbol) generic = true;
                        else requests.Add(request);
                    }

                Walk(type, handler, requests, ref generic);
            }
        }
    }
}
