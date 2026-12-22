using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Elarion.Generators;

/// <summary>
/// Reports an enqueue of a command whose handler in the same compilation declares no <c>[Job]</c> (<c>ELJOB004</c>,
/// ADR-0221), an enqueue into a queue its job does not declare (<c>ELJOB013</c>, spec 0084, FR-004), and a search or a
/// cancel by key of a waiting job that a key does not name (<c>ELJOB012</c>, spec 0073, FR-008), and a job's saved state
/// whose type the build cannot know (<c>ELJOB014</c>, spec 0082), at the call, so the mistake shows where it is made and
/// not when the job would have run.
/// </summary>
/// <remarks>
/// <para>
/// The analyzer judges a call of <c>IJobs.EnqueueAsync&lt;TCommand&gt;</c>, <c>FindWaitingAsync&lt;TCommand&gt;</c> or
/// <c>CancelWaitingAsync&lt;TCommand&gt;</c> only when <c>TCommand</c> is a concrete type declared in this compilation and
/// a handler of it is declared here too. A type parameter, a command of another assembly, and a command whose handler
/// lives elsewhere are left to the run-time check, which throws and names the command (spec 0068, FR-006; spec 0073,
/// FR-008). The handlers are found once per compilation, the first time such a call is seen.
/// </para>
/// <para>
/// The queue of an enqueue is judged where the call creates its <c>JobOptions</c> with an initializer whose <c>Queue</c>
/// is a constant: <c>new JobOptions { Queue = "ocr-premium" }</c>. Options built elsewhere, and a queue computed at run
/// time, are left to the enqueue, which refuses an undeclared queue before it stores anything.
/// </para>
/// <para>
/// A key names one waiting job only of a job under <c>WhenWaiting.Keep</c>, <c>Replace</c> or <c>Merge</c> whose
/// <c>[JobKey]</c> names a member, and only by a value of that member's type: <c>string</c>, <c>Guid</c>, or <c>long</c>
/// for an integral or enum member. Anything else is <c>ELJOB012</c>.
/// </para>
/// <para>
/// The <c>T</c> of <c>IJobContext.SaveAsync&lt;T&gt;</c> and <c>LoadAsync&lt;T&gt;</c> is a root of the JSON metadata the
/// generator writes for the module the call is in, so a job needs no context of its own for its state. A <c>T</c> that is
/// or contains a type parameter, such as in a helper generic over the state, names no type the generator could describe,
/// and the first save would fail; that is <c>ELJOB014</c>.
/// </para>
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class JobEnqueueAnalyzer : DiagnosticAnalyzer {
    private const string JobsMetadataName = "Elarion.Abstractions.Jobs.IJobs";
    private const string JobOptionsMetadataName = "Elarion.Abstractions.Jobs.JobOptions";
    private const string EnqueueMethodName = "EnqueueAsync";
    private const string FindWaitingMethodName = "FindWaitingAsync";
    private const string CancelWaitingMethodName = "CancelWaitingAsync";

    // WhenWaiting.Add's value in Elarion.Abstractions, the default of [Job].
    private const int WhenWaitingAdd = 0;

    private static readonly DiagnosticDescriptor EnqueueWithoutJobDescriptor = new(
        "ELJOB004",
        "The enqueued command's handler is no job",
        "The command '{0}' is enqueued, but its handler '{1}' declares no [Job], so no worker could run it; add "
        + "[Job(\"name\")] to the handler",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor WaitingKeyDescriptor = new(
        "ELJOB012",
        "A key does not name one waiting job",
        "'{0}' cannot name a waiting job of the command '{1}' by a key: {2}",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor UndeclaredQueueDescriptor = new(
        "ELJOB013",
        "The enqueue names a queue its job does not declare",
        "The command '{0}' is enqueued into the queue '{1}', but its job '{2}' declares the queues {3}, so the enqueue "
        + "would be refused; name one of them, or list the queue in the OtherQueues of its [Job]",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    private static readonly DiagnosticDescriptor OpenStateDescriptor = new(
        "ELJOB014",
        "A job's saved state has a type the build cannot know",
        "IJobContext.{0} stores or reads the job's state as '{1}', which is or contains a type parameter, so the build cannot add "
        + "the state's type to its module's JSON metadata and the call would fail at run time; call {0} with the concrete "
        + "type, such as from the job's handler",
        "Elarion.Generators",
        DiagnosticSeverity.Error,
        true);

    private static readonly ImmutableArray<DiagnosticDescriptor> SupportedDiagnosticsArray =
        ImmutableArray.Create(EnqueueWithoutJobDescriptor, WaitingKeyDescriptor, UndeclaredQueueDescriptor,
            OpenStateDescriptor);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => SupportedDiagnosticsArray;

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context) {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(start => {
            if (start.Compilation.GetTypeByMetadataName(JobsMetadataName) is not { } jobs)
                return;

            var handlers = new Lazy<ConcurrentDictionary<ITypeSymbol, Handlers>>(
                () => FindHandlers(start.Compilation.Assembly), isThreadSafe: true);
            start.RegisterOperationAction(
                operation => Analyze(operation, jobs, start.Compilation.Assembly, handlers),
                OperationKind.Invocation);
        });
    }

    private static void Analyze(
        OperationAnalysisContext context,
        INamedTypeSymbol jobs,
        IAssemblySymbol assembly,
        Lazy<ConcurrentDictionary<ITypeSymbol, Handlers>> handlers) {
        var invocation = (IInvocationOperation)context.Operation;
        var method = invocation.TargetMethod;
        if (JsonMetadataPlanner.JobStateType(method) is { } state) {
            if (JsonMetadataPlanner.IsOpen(state))
                context.ReportDiagnostic(Diagnostic.Create(OpenStateDescriptor, invocation.Syntax.GetLocation(),
                    method.Name, state.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat)));
            return;
        }

        var byKey = method.Name is FindWaitingMethodName or CancelWaitingMethodName;
        if ((method.Name != EnqueueMethodName && !byKey) || method.TypeArguments.Length != 1
                                                         || !IsJobs(method.ContainingType, jobs))
            return;

        if (method.TypeArguments[0] is not INamedTypeSymbol command
            || !SymbolEqualityComparer.Default.Equals(command.ContainingAssembly, assembly))
            return;

        if (!handlers.Value.TryGetValue(command, out var found))
            return;

        var display = command.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
        if (!byKey) {
            if (!found.HasJob)
                context.ReportDiagnostic(Diagnostic.Create(
                    EnqueueWithoutJobDescriptor, invocation.Syntax.GetLocation(), display, found.First));
            else if (ConstantQueue(invocation) is (string queue, Location location) && !found.Queues.Contains(queue))
                context.ReportDiagnostic(Diagnostic.Create(
                    UndeclaredQueueDescriptor, location, display, queue, found.JobName,
                    string.Join(", ", found.Queues.Select(static name => $"'{name}'"))));
            return;
        }

        if (WaitingKeyProblem(found, method.Parameters.Length > 0 ? method.Parameters[0].Type : null) is { } problem)
            context.ReportDiagnostic(Diagnostic.Create(
                WaitingKeyDescriptor, invocation.Syntax.GetLocation(), method.Name, display, problem));
    }

    // The queue a call's options name as a constant in the initializer of the JobOptions it creates, and where it is
    // assigned (spec 0084, FR-004); null for options built elsewhere, a queue computed at run time, or a null queue.
    private static (string Queue, Location Location)? ConstantQueue(IInvocationOperation invocation) {
        foreach (var argument in invocation.Arguments) {
            if (argument.Parameter?.Type.ToDisplayString() != JobOptionsMetadataName)
                continue;

            var value = argument.Value;
            while (value is IConversionOperation conversion)
                value = conversion.Operand;

            if (value is not IObjectCreationOperation { Initializer: { } initializer })
                return null;

            foreach (var member in initializer.Initializers)
                if (member is ISimpleAssignmentOperation {
                        Target: IPropertyReferenceOperation { Property.Name: "Queue" }, Value: var assigned
                    } && assigned.ConstantValue is { HasValue: true, Value: string queue })
                    return (queue, assigned.Syntax.GetLocation());

            return null;
        }

        return null;
    }

    // Why a key of `keyType` does not name one waiting job of the command, or null when it does (spec 0073, FR-008).
    private static string? WaitingKeyProblem(Handlers found, ITypeSymbol? keyType) {
        if (!found.HasJob)
            return $"its handler '{found.First}' declares no [Job]; add [Job(\"name\")] to the handler";

        if (found.WhenWaiting == WhenWaitingAdd)
            return $"the job of '{found.JobHandler}' is declared with WhenWaiting.Add, so many of its jobs may wait under "
                   + "one key; declare WhenWaiting.Keep, Replace or Merge, or cancel a job by the id its enqueue answered";

        if (found.KeyType is null)
            return $"the job of '{found.JobHandler}' declares no [JobKey] with a member, so no value names its job; add "
                   + "[JobKey(\"scope\", nameof(Command.Member))] to the handler";

        var given = keyType is null ? null : HandlerRegistrationGenerator.WaitingKeyType(keyType);
        if (given == found.KeyType)
            return null;

        return $"the key is a '{Display(given)}', but the [JobKey] member of the job of '{found.JobHandler}' takes a "
               + $"'{Display(found.KeyType)}'; pass the value of that member";
    }

    private static string Display(string? keyType) {
        return keyType switch {
            "global::System.Guid" => "Guid",
            null => "?",
            _ => keyType
        };
    }

    // IJobs itself, or a class that implements it (a call on the concrete store, or on a test double).
    private static bool IsJobs(INamedTypeSymbol? type, INamedTypeSymbol jobs) {
        if (type is null)
            return false;

        if (SymbolEqualityComparer.Default.Equals(type, jobs))
            return true;

        foreach (var contract in type.AllInterfaces)
            if (SymbolEqualityComparer.Default.Equals(contract, jobs))
                return true;

        return false;
    }

    // The handlers declared in this compilation, by request type: whether one of them declares [Job], and the first's name.
    private static ConcurrentDictionary<ITypeSymbol, Handlers> FindHandlers(IAssemblySymbol assembly) {
        var result = new ConcurrentDictionary<ITypeSymbol, Handlers>(SymbolEqualityComparer.Default);
        Walk(assembly.GlobalNamespace, result);
        return result;
    }

    private static void Walk(INamespaceOrTypeSymbol container, ConcurrentDictionary<ITypeSymbol, Handlers> result) {
        foreach (var member in container.GetMembers()) {
            if (member is INamespaceSymbol @namespace) {
                Walk(@namespace, result);
                continue;
            }

            if (member is not INamedTypeSymbol type)
                continue;

            if (type.TypeKind == TypeKind.Class && !type.IsAbstract && !type.IsGenericType
                && HandlerShape.FindHandlerInterface(type) is { } handler) {
                var request = handler.TypeArguments[0];
                var found = Read(type, request);
                result.AddOrUpdate(
                    request,
                    _ => found,
                    (_, existing) => existing.HasJob || !found.HasJob ? existing : found with { First = existing.First });
            }

            Walk(type, result);
        }
    }

    // A handler of a request: whether it declares [Job], and for a job its WhenWaiting value and the type of the value its
    // [JobKey] member is found by (null without one).
    private static Handlers Read(INamedTypeSymbol type, ITypeSymbol request) {
        AttributeData? job = null;
        AttributeData? key = null;
        foreach (var attribute in type.GetAttributes())
            switch (attribute.AttributeClass?.ToDisplayString()) {
                case HandlerRegistrationGenerator.JobAttributeMetadataName:
                    job = attribute;
                    break;
                case HandlerRegistrationGenerator.JobKeyAttributeMetadataName:
                    key = attribute;
                    break;
            }

        if (job is null)
            return new Handlers(false, type.Name, type.Name, WhenWaitingAdd, null, "", []);

        var whenWaiting = WhenWaitingAdd;
        var queue = "default";
        var otherQueues = new List<string>();
        foreach (var named in job.NamedArguments)
            switch (named.Key) {
                case "WhenWaiting" when named.Value.Value is int value:
                    whenWaiting = value;
                    break;
                case "Queue" when named.Value.Value is string name:
                    queue = name;
                    break;
                case "OtherQueues" when named.Value.Kind == TypedConstantKind.Array:
                    foreach (var other in named.Value.Values)
                        if (other.Value is string name)
                            otherQueues.Add(name);
                    break;
            }

        var jobName = job.ConstructorArguments.Length > 0 && job.ConstructorArguments[0].Value is string declared
            ? declared
            : type.Name;

        string? keyType = null;
        if (key is { ConstructorArguments.Length: > 1 } && key.ConstructorArguments[1].Value is string memberName
            && HandlerRegistrationGenerator.FindKeyMember(request, memberName) is { } member) {
            var memberType = member switch {
                IPropertySymbol property => property.Type,
                IFieldSymbol field => field.Type,
                _ => null
            };
            keyType = memberType is null ? null : HandlerRegistrationGenerator.WaitingKeyType(memberType);
        }

        return new Handlers(true, type.Name, type.Name, whenWaiting, keyType, jobName,
            [queue, .. otherQueues.Where(other => other != queue).Distinct()]);
    }

    // A handler of a request; for a job also its name and the queues it declares, its default first.
    private sealed record Handlers(
        bool HasJob, string First, string JobHandler, int WhenWaiting, string? KeyType, string JobName,
        ImmutableArray<string> Queues);
}
