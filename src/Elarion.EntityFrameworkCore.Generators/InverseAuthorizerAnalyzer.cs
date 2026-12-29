using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Elarion.EntityFrameworkCore.Generators;

/// <summary>
/// Reports a rule passed to <c>WhereAuthorizedFor</c> or <c>WhereAuthorizedForAll</c> that contains a part which
/// cannot be inverted (<c>ELAUTH011</c>): <c>QueryAuthorizers.From</c>, <c>QueryAuthorizers.When</c>, or an
/// authorizer type that does not implement <c>IPrincipalQueryAuthorizer&lt;T&gt;</c>. The call would throw
/// <c>NotSupportedException</c> the first time it runs; the diagnostic says so at build time.
/// </summary>
/// <remarks>
/// <para>
/// The rule is followed from the argument through what the compilation states in source: the building blocks of
/// <c>QueryAuthorizers</c> and their arguments, <c>readonly</c> fields and get-only properties with an initializer,
/// expression-bodied properties, locals assigned once, and methods of the compilation that return an authorizer,
/// with their parameters bound to the arguments of the call. Anything else (a registered service, a field that is
/// assigned elsewhere, a method of another assembly) ends the search without a diagnostic: the analyzer reports
/// only what it can prove.
/// </para>
/// <para>
/// <c>ForOperations</c> is not searched: its inverse consults the wrapped rule only for the listed operations, so
/// a <c>From</c> inside it throws only when the operation asked is one of them, which the analyzer cannot know.
/// </para>
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class InverseAuthorizerAnalyzer : DiagnosticAnalyzer {
    private const string Namespace = "Elarion.EntityFrameworkCore.Authorization";

    private static readonly DiagnosticDescriptor NotInvertible = new(
        "ELAUTH011",
        "Rule cannot list the principals it admits",
        "'{0}' cannot be asked which principals it admits: it contains {1}, so '{2}' throws NotSupportedException "
        + "when it runs; state that part with ForUser, WhenPermission, WhenRole, UnlessClaim, Rows or a "
        + "[ResourceFilter], or implement IPrincipalQueryAuthorizer<T> on it",
        "Elarion.EntityFrameworkCore",
        DiagnosticSeverity.Warning,
        true,
        "WhereAuthorizedFor and WhereAuthorizedForAll read the rule as a relation between a row and a principal, "
        + "and refuse a rule with a part that has none rather than answer for the rest. QueryAuthorizers.From and "
        + "QueryAuthorizers.When hold an opaque delegate over the live principal, and an authorizer type that does "
        + "not implement IPrincipalQueryAuthorizer<T> offers no relation.",
        customTags: WellKnownDiagnosticTags.CompilationEnd);

    private static readonly ImmutableArray<DiagnosticDescriptor> SupportedDiagnosticsArray =
        ImmutableArray.Create(NotInvertible);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => SupportedDiagnosticsArray;

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context) {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(start => {
            var types = KnownTypes.Find(start.Compilation);
            if (types is null)
                return;

            var state = new State(types);
            start.RegisterOperationAction(
                operation => state.AddInitializer((ISymbolInitializerOperation)operation.Operation),
                OperationKind.FieldInitializer, OperationKind.PropertyInitializer);
            start.RegisterOperationAction(
                operation => state.AddReturn(operation.ContainingSymbol, (IReturnOperation)operation.Operation),
                OperationKind.Return);
            start.RegisterOperationAction(
                operation => state.AddCall((IInvocationOperation)operation.Operation),
                OperationKind.Invocation);
            start.RegisterCompilationEndAction(state.Report);
        });
    }

    private sealed class KnownTypes {
        private KnownTypes(
            INamedTypeSymbol authorizers, INamedTypeSymbol queryable, INamedTypeSymbol authorizer, INamedTypeSymbol invertible) {
            Authorizers = authorizers;
            Queryable = queryable;
            Authorizer = authorizer;
            Invertible = invertible;
        }

        public INamedTypeSymbol Authorizers { get; }

        public INamedTypeSymbol Queryable { get; }

        public INamedTypeSymbol Authorizer { get; }

        public INamedTypeSymbol Invertible { get; }

        public static KnownTypes? Find(Compilation compilation) {
            var authorizers = compilation.GetTypeByMetadataName(Namespace + ".QueryAuthorizers");
            var queryable = compilation.GetTypeByMetadataName(Namespace + ".QueryableAuthorizationExtensions");
            var authorizer = compilation.GetTypeByMetadataName(Namespace + ".IQueryAuthorizer`1");
            var invertible = compilation.GetTypeByMetadataName(Namespace + ".IPrincipalQueryAuthorizer`1");
            return authorizers is null || queryable is null || authorizer is null || invertible is null
                ? null
                : new KnownTypes(authorizers, queryable, authorizer, invertible);
        }

        public bool IsAuthorizer(ITypeSymbol? type)
            => type is INamedTypeSymbol named
               && (SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, Authorizer)
                   || named.AllInterfaces.Any(i => SymbolEqualityComparer.Default.Equals(i.OriginalDefinition, Authorizer)));

        public bool IsInvertible(ITypeSymbol type)
            => SymbolEqualityComparer.Default.Equals(type.OriginalDefinition, Invertible)
               || type.AllInterfaces.Any(i => SymbolEqualityComparer.Default.Equals(i.OriginalDefinition, Invertible));
    }

    // A part that has no inverse, and where it is stated.
    private sealed class Finding {
        public Finding(string description, Location location) {
            Description = description;
            Location = location;
        }

        public string Description { get; }

        public Location Location { get; }
    }

    // What a parameter is bound to while a method's returns are searched: the argument, read in the caller's frame.
    private sealed class Frame {
        public Frame(IReadOnlyDictionary<IParameterSymbol, IOperation> arguments, Frame? caller) {
            Arguments = arguments;
            Caller = caller;
        }

        public IReadOnlyDictionary<IParameterSymbol, IOperation> Arguments { get; }

        public Frame? Caller { get; }
    }

    private sealed class State {
        private readonly KnownTypes _types;
        private readonly ConcurrentDictionary<ISymbol, IOperation> _initializers = new(SymbolEqualityComparer.Default);
        private readonly ConcurrentDictionary<ISymbol, ConcurrentBag<IOperation>> _returns = new(SymbolEqualityComparer.Default);
        private readonly ConcurrentBag<(IInvocationOperation Call, IOperation Argument)> _calls = [];

        public State(KnownTypes types) => _types = types;

        public void AddInitializer(ISymbolInitializerOperation initializer) {
            switch (initializer) {
                case IFieldInitializerOperation field:
                    foreach (var symbol in field.InitializedFields) {
                        if (symbol.IsReadOnly && _types.IsAuthorizer(symbol.Type))
                            _initializers[symbol] = field.Value;
                    }

                    break;
                case IPropertyInitializerOperation property:
                    foreach (var symbol in property.InitializedProperties) {
                        if ((symbol.SetMethod is null || symbol.SetMethod.IsInitOnly) && _types.IsAuthorizer(symbol.Type))
                            _initializers[symbol] = property.Value;
                    }

                    break;
            }
        }

        public void AddReturn(ISymbol owner, IReturnOperation operation) {
            if (operation.ReturnedValue is not { } value || owner is not IMethodSymbol method
                || !_types.IsAuthorizer(method.ReturnType))
                return;

            // A return inside a lambda or a local function belongs to that, not to the method.
            for (var parent = operation.Parent; parent is not null; parent = parent.Parent) {
                if (parent is IAnonymousFunctionOperation or ILocalFunctionOperation)
                    return;
            }

            _returns.GetOrAdd(method.OriginalDefinition, _ => []).Add(value);
        }

        public void AddCall(IInvocationOperation invocation) {
            var method = invocation.TargetMethod;
            if (method.Name is not ("WhereAuthorizedFor" or "WhereAuthorizedForAll")
                || !SymbolEqualityComparer.Default.Equals(method.ContainingType, _types.Queryable))
                return;

            var argument = invocation.Arguments.FirstOrDefault(a => a.Parameter?.Name == "authorizer");
            if (argument is not null)
                _calls.Add((invocation, argument.Value));
        }

        public void Report(CompilationAnalysisContext context) {
            foreach (var (call, argument) in _calls) {
                context.CancellationToken.ThrowIfCancellationRequested();
                if (Search(argument, null, new HashSet<ISymbol>(SymbolEqualityComparer.Default)) is not { } finding)
                    continue;

                var additional = finding.Location.IsInSource && finding.Location != argument.Syntax.GetLocation()
                    ? [finding.Location]
                    : Array.Empty<Location>();
                context.ReportDiagnostic(Diagnostic.Create(
                    NotInvertible,
                    argument.Syntax.GetLocation(),
                    additional,
                    argument.Syntax.ToString(),
                    finding.Description,
                    call.TargetMethod.Name));
            }
        }

        private Finding? Search(IOperation? operation, Frame? frame, HashSet<ISymbol> visiting) {
            while (operation is IConversionOperation or IParenthesizedOperation) {
                operation = operation is IConversionOperation conversion
                    ? conversion.Operand
                    : ((IParenthesizedOperation)operation).Operand;
            }

            switch (operation) {
                case null:
                    return null;
                case IInvocationOperation invocation:
                    return SearchInvocation(invocation, frame, visiting);
                case IObjectCreationOperation creation:
                    return creation.Type is { } created && !_types.IsInvertible(created)
                        ? new Finding($"'{created.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}', "
                                      + "which does not implement IPrincipalQueryAuthorizer<T>", creation.Syntax.GetLocation())
                        : null;
                case IFieldReferenceOperation field:
                    return SearchSymbol(field.Field.OriginalDefinition, visiting);
                case IPropertyReferenceOperation property:
                    return SearchSymbol(property.Property.OriginalDefinition, visiting)
                           ?? (property.Property.GetMethod is { } getter
                               ? SearchReturns(getter.OriginalDefinition, null, visiting)
                               : null);
                case ILocalReferenceOperation local:
                    return Search(SingleAssignment(local), frame, visiting);
                case IParameterReferenceOperation parameter:
                    return frame is not null && frame.Arguments.TryGetValue(parameter.Parameter, out var bound)
                        ? Search(bound, frame.Caller, visiting)
                        : null;
                case IConditionalOperation conditional:
                    return Search(conditional.WhenTrue, frame, visiting) ?? Search(conditional.WhenFalse, frame, visiting);
                case ICoalesceOperation coalesce:
                    return Search(coalesce.Value, frame, visiting) ?? Search(coalesce.WhenNull, frame, visiting);
                default:
                    return null;
            }
        }

        private Finding? SearchInvocation(IInvocationOperation invocation, Frame? frame, HashSet<ISymbol> visiting) {
            var method = invocation.TargetMethod;
            if (SymbolEqualityComparer.Default.Equals(method.ContainingType, _types.Authorizers)) {
                switch (method.Name) {
                    case "From" or "When":
                        return new Finding(
                            $"'QueryAuthorizers.{method.Name}', which holds a delegate over the live principal",
                            invocation.Syntax.GetLocation());
                    case "ForOperations":
                        return null;
                }

                foreach (var argument in invocation.Arguments) {
                    if (SearchArgument(argument.Value, frame, visiting) is { } found)
                        return found;
                }

                return null;
            }

            if (!_returns.ContainsKey(method.OriginalDefinition))
                return null;

            var arguments = new Dictionary<IParameterSymbol, IOperation>(SymbolEqualityComparer.Default);
            foreach (var argument in invocation.Arguments) {
                if (argument.Parameter is { } parameter)
                    arguments[parameter.OriginalDefinition] = argument.Value;
            }

            return SearchReturns(method.OriginalDefinition, new Frame(arguments, frame), visiting);
        }

        // An argument of a building block: an authorizer, or the params array of authorizers AnyOf and AllOf take.
        private Finding? SearchArgument(IOperation value, Frame? frame, HashSet<ISymbol> visiting) {
            if (value is IArrayCreationOperation { Initializer: { } initializer }) {
                foreach (var element in initializer.ElementValues) {
                    if (Search(element, frame, visiting) is { } found)
                        return found;
                }

                return null;
            }

            if (value is ICollectionExpressionOperation collection) {
                foreach (var element in collection.Elements) {
                    if (Search(element, frame, visiting) is { } found)
                        return found;
                }

                return null;
            }

            return _types.IsAuthorizer(value.Type) || value is IConversionOperation
                ? Search(value, frame, visiting)
                : null;
        }

        private Finding? SearchSymbol(ISymbol symbol, HashSet<ISymbol> visiting) {
            if (!_initializers.TryGetValue(symbol, out var value) || !visiting.Add(symbol))
                return null;
            try {
                return Search(value, null, visiting);
            }
            finally {
                visiting.Remove(symbol);
            }
        }

        private Finding? SearchReturns(IMethodSymbol method, Frame? frame, HashSet<ISymbol> visiting) {
            if (!_returns.TryGetValue(method, out var values) || !visiting.Add(method))
                return null;
            try {
                foreach (var value in values) {
                    if (Search(value, frame, visiting) is { } found)
                        return found;
                }

                return null;
            }
            finally {
                visiting.Remove(method);
            }
        }

        // The initializer of a local that is never assigned again in its body; anything else is not followed.
        private static IOperation? SingleAssignment(ILocalReferenceOperation reference) {
            var root = (IOperation)reference;
            while (root.Parent is not null)
                root = root.Parent;

            IOperation? initializer = null;
            foreach (var descendant in root.DescendantsAndSelf()) {
                switch (descendant) {
                    case IVariableDeclaratorOperation declarator
                        when SymbolEqualityComparer.Default.Equals(declarator.Symbol, reference.Local):
                        initializer = declarator.Initializer?.Value;
                        break;
                    case IAssignmentOperation { Target: ILocalReferenceOperation target }
                        when SymbolEqualityComparer.Default.Equals(target.Local, reference.Local):
                        return null;
                    case IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out, Value: ILocalReferenceOperation passed }
                        when SymbolEqualityComparer.Default.Equals(passed.Local, reference.Local):
                        return null;
                }
            }

            return initializer;
        }
    }
}
