using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Elarion.Generators;

/// <summary>
/// Reports, at the place it is written, what a method of a durable object does that its declaration forbids (spec 0074):
/// a <c>[ReadsOnly]</c> method that changes the state or the alarm (<c>ELDUR004</c>, FR-013), and an alarm set in a class
/// that does not implement <c>IDurableAlarm</c> (<c>ELDUR005</c>, FR-027).
/// </summary>
/// <remarks>
/// <para>
/// <b>What is looked at.</b> The methods of a class with <c>[DurableObject]</c>, everything inside them (local functions
/// and lambdas included), and for a <c>[ReadsOnly]</c> method the methods of the same class that it calls or names, from
/// there on. A change is an assignment to <c>IDurableObjectContext.State</c> or a call of its <c>Clear</c>,
/// <c>SetAlarm</c> or <c>ClearAlarm</c>, on whatever context the code holds. The code of another type, a service or a
/// delegate is not looked into: a change made there throws when the call runs, as the runtime refuses it.
/// </para>
/// <para>
/// The analysis registers per type, so a keystroke re-reads only the object it touches. The declaration of the class
/// (<c>ELDUR001</c> to <c>ELDUR003</c>) is <see cref="DurableObjectRegistrationGenerator"/>'s.
/// </para>
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class DurableObjectMethodAnalyzer : DiagnosticAnalyzer {
    private const string Category = "Elarion.Generators";

    internal static readonly DiagnosticDescriptor ReadsOnlyChanges = new(
        "ELDUR004",
        "A [ReadsOnly] method of a durable object changes it",
        "Method '{0}' of durable object '{1}' is [ReadsOnly], but {2}: a [ReadsOnly] call waits for no other call and saves "
        + "nothing, so the change would be lost. Remove [ReadsOnly], or make the change in a method without it.",
        Category,
        DiagnosticSeverity.Error,
        true);

    internal static readonly DiagnosticDescriptor AlarmWithoutHandler = new(
        "ELDUR005",
        "A durable object sets an alarm without IDurableAlarm",
        "Durable object '{0}' sets an alarm, but does not implement IDurableAlarm, so nothing would run when the alarm is "
        + "due. Implement IDurableAlarm.OnAlarmAsync, or do not set the alarm.",
        Category,
        DiagnosticSeverity.Error,
        true);

    private static readonly ImmutableArray<DiagnosticDescriptor> SupportedDiagnosticsArray =
        ImmutableArray.Create(ReadsOnlyChanges, AlarmWithoutHandler);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => SupportedDiagnosticsArray;

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context) {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(start => {
            var compilation = start.Compilation;
            if (compilation.GetTypeByMetadataName(DurableObjectRegistrationGenerator.DurableObjectAttributeMetadataName) is not
                    { } attribute
                || compilation.GetTypeByMetadataName(DurableObjectRegistrationGenerator.ContextMetadataName) is not { } contextType)
                return;

            var alarm = compilation.GetTypeByMetadataName(DurableObjectRegistrationGenerator.AlarmMetadataName);
            var readsOnly = compilation.GetTypeByMetadataName(DurableObjectRegistrationGenerator.ReadsOnlyMetadataName);
            start.RegisterSymbolStartAction(symbolStart => StartType(symbolStart, attribute, contextType, alarm, readsOnly),
                SymbolKind.NamedType);
        });
    }

    private static void StartType(SymbolStartAnalysisContext context, INamedTypeSymbol attribute,
        INamedTypeSymbol contextType, INamedTypeSymbol? alarm, INamedTypeSymbol? readsOnly) {
        var type = (INamedTypeSymbol)context.Symbol;
        if (type.TypeKind != TypeKind.Class
            || !type.GetAttributes().Any(a => SymbolEqualityComparer.Default.Equals(a.AttributeClass, attribute)))
            return;

        var facts = new ConcurrentDictionary<IMethodSymbol, MethodFacts>(SymbolEqualityComparer.Default);
        context.RegisterOperationBlockAction(block => {
            if (block.OwningSymbol is not IMethodSymbol method
                || !SymbolEqualityComparer.Default.Equals(method.ContainingType, type))
                return;

            facts[Normalize(method)] = Collect(block.OperationBlocks, type, contextType);
        });
        context.RegisterSymbolEndAction(end => Report(end, type, alarm, readsOnly, facts));
    }

    private static IMethodSymbol Normalize(IMethodSymbol method) {
        var original = method.OriginalDefinition;
        return original.PartialImplementationPart ?? original;
    }

    // The changes one method of the object makes where the build sees them, and the methods of the object it calls.
    private static MethodFacts Collect(ImmutableArray<IOperation> blocks, INamedTypeSymbol type, INamedTypeSymbol contextType) {
        var facts = new MethodFacts();
        foreach (var block in blocks)
        foreach (var operation in block.DescendantsAndSelf())
            switch (operation) {
                case IInvocationOperation invocation
                    when IsContextMember(invocation.TargetMethod, contextType)
                         && invocation.TargetMethod.Name is "Clear" or "SetAlarm" or "ClearAlarm":
                    facts.Changes.Add(new Change(invocation.TargetMethod.Name, $"calls {invocation.TargetMethod.Name}",
                        invocation.Syntax.GetLocation()));
                    break;
                case IPropertyReferenceOperation { Property.Name: "State" } property
                    when IsContextMember(property.Property, contextType)
                         && property.Parent is IAssignmentOperation assignment
                         && ReferenceEquals(assignment.Target, property):
                    facts.Changes.Add(new Change("State", "assigns the state", assignment.Syntax.GetLocation()));
                    break;
                case IInvocationOperation invocation
                    when SymbolEqualityComparer.Default.Equals(invocation.TargetMethod.ContainingType, type):
                    facts.Calls.Add(Normalize(invocation.TargetMethod));
                    break;
                case IMethodReferenceOperation reference
                    when SymbolEqualityComparer.Default.Equals(reference.Method.ContainingType, type):
                    facts.Calls.Add(Normalize(reference.Method));
                    break;
            }

        return facts;
    }

    private static bool IsContextMember(ISymbol member, INamedTypeSymbol contextType) {
        return SymbolEqualityComparer.Default.Equals(member.ContainingType?.OriginalDefinition, contextType);
    }

    private static void Report(SymbolAnalysisContext context, INamedTypeSymbol type, INamedTypeSymbol? alarm,
        INamedTypeSymbol? readsOnly, ConcurrentDictionary<IMethodSymbol, MethodFacts> facts) {
        var display = type.ToDisplayString();

        // ELDUR005: every SetAlarm of a class that cannot receive its alarm.
        if (alarm is null || !type.AllInterfaces.Any(i => SymbolEqualityComparer.Default.Equals(i, alarm)))
            foreach (var change in facts.Values.SelectMany(static f => f.Changes).Where(static c => c.Member == "SetAlarm")
                         .OrderBy(static c => c.Location.SourceSpan.Start))
                context.ReportDiagnostic(Diagnostic.Create(AlarmWithoutHandler, change.Location, display));

        if (readsOnly is null) return;

        // ELDUR004: the changes a [ReadsOnly] method makes, itself or in a method of the object it reaches; each place once.
        var reported = new HashSet<Location>();
        foreach (var method in facts.Keys.OrderBy(static m => m.Locations.FirstOrDefault()?.SourceSpan.Start ?? 0)) {
            if (!method.GetAttributes().Any(a => SymbolEqualityComparer.Default.Equals(a.AttributeClass, readsOnly)))
                continue;

            var seen = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default) { method };
            var pending = new Queue<IMethodSymbol>();
            pending.Enqueue(method);
            while (pending.Count > 0) {
                var current = pending.Dequeue();
                if (!facts.TryGetValue(current, out var found)) continue;

                foreach (var change in found.Changes) {
                    if (!reported.Add(change.Location)) continue;

                    var where = SymbolEqualityComparer.Default.Equals(current, method) ? string.Empty : $" in '{current.Name}'";
                    context.ReportDiagnostic(Diagnostic.Create(ReadsOnlyChanges, change.Location, method.Name, display,
                        change.What + where));
                }

                foreach (var callee in found.Calls)
                    if (seen.Add(callee))
                        pending.Enqueue(callee);
            }
        }
    }

    // A change of the object: the member (State, Clear, SetAlarm, ClearAlarm), how the message says it, and where.
    private sealed record Change(string Member, string What, Location Location);

    private sealed class MethodFacts {
        public List<Change> Changes { get; } = [];

        public HashSet<IMethodSymbol> Calls { get; } = new(SymbolEqualityComparer.Default);
    }
}
