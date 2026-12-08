using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Elarion.Generators;

/// <summary>
/// The contract call (ADR-0172): a <c>[Service]</c> of a module that implements a module contract gets, per contract, a
/// generated forwarder that runs every call through the contract as the implementation's module code
/// (<c>ModuleCode.Enter(typeof(Impl))</c>), so a call from another module switches to the callee's module, and its
/// database role, and back when it returns. The registration puts the forwarder between the contract and the
/// implementation only while the host tracks module code.
/// </summary>
/// <remarks>
/// <para>
/// A module contract is an interface another module may inject: a type of a module contract assembly
/// (<c>[assembly: ModuleContracts]</c>), or an interface marked <c>[ModuleContract]</c>, <c>[ExtensionPoint]</c> or
/// <c>[RequiredPort]</c>, in any assembly. The forwarder implements every member explicitly, so overloads, members of
/// base interfaces (reached through a cast to the declaring interface, which hiding cannot confuse) and default members
/// need nothing special.
/// </para>
/// <para>
/// Every forwarded call is synchronous: it enters the module code, calls the implementation and leaves it again before
/// returning what the implementation returned. A <c>Task</c> or <c>ValueTask</c> needs no <c>async</c> forwarder, because
/// the implementation starts inside the scope, so each of its continuations carries the callee's module code (the
/// execution context is captured where it awaits), while the caller, once the call returns, is its own module again. Only
/// work that starts after the call returns would escape the scope, which is why an <c>IAsyncEnumerable&lt;T&gt;</c> is
/// wrapped (its body runs on each <c>MoveNextAsync</c>), and why a lazy <c>IEnumerable&lt;T&gt;</c>, a delegate or any
/// other deferred value runs as whoever calls it later.
/// </para>
/// </remarks>
internal static class ModuleContractForwarders {
    private const string ModuleCodeEnter = "global::Elarion.Abstractions.Modules.ModuleCode.Enter";
    private const string AsyncEnumerableWrapper = "global::Elarion.Modules.ModuleCodeAsyncEnumerable";
    private const string ExtensionPointAttribute = "Elarion.Abstractions.Modules.ExtensionPointAttribute";
    private const string RequiredPortAttribute = "Elarion.Abstractions.Modules.RequiredPortAttribute";
    private const string AsyncEnumerableDefinition = "System.Collections.Generic.IAsyncEnumerable<T>";
    private const string CodeAnalysisNamespace = "System.Diagnostics.CodeAnalysis";

    // The attributes of System.Diagnostics.CodeAnalysis that a member's implementation must repeat: the nullable-analysis
    // annotations (a missing one is a warning) and [UnscopedRef] (a missing one changes the ref-safety rules).
    private static readonly ImmutableHashSet<string> RepeatedAttributes = ImmutableHashSet.Create(
        StringComparer.Ordinal,
        "AllowNullAttribute", "DisallowNullAttribute", "MaybeNullAttribute", "NotNullAttribute",
        "MaybeNullWhenAttribute", "NotNullWhenAttribute", "NotNullIfNotNullAttribute", "DoesNotReturnAttribute",
        "DoesNotReturnIfAttribute", "UnscopedRefAttribute");

    private static readonly SymbolDisplayFormat TypeFormat = SymbolDisplayFormat.FullyQualifiedFormat
        .AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    /// <summary>
    /// ELSG021: a contract whose calls the generated forwarder cannot switch. A warning, since the service still works:
    /// only on a host that enforces module boundaries do its calls run as the caller's module.
    /// </summary>
    public static readonly DiagnosticDescriptor ContractCallNotSwitched = new(
        "ELSG021",
        "Module contract call does not switch module code",
        "'{0}' implements module contract '{1}', but calls through it cannot switch to its module: {2}. On a host that " +
        "enforces module boundaries they run as the calling module; enter ModuleCode in the implementation instead.",
        "Elarion.Generators",
        DiagnosticSeverity.Warning,
        true);

    /// <summary>One generated forwarder: the contract it implements, its class name and its rendered members.</summary>
    internal sealed record Forwarder(string ContractFqn, string ClassName, string Members);

    /// <summary>The forwarders of a service's registered contracts, and the contracts it could not forward.</summary>
    internal sealed record Discovery(EquatableArray<Forwarder> Forwarders, EquatableArray<DiagnosticInfo> Diagnostics) {
        public static readonly Discovery None = new(EquatableArray<Forwarder>.Empty, EquatableArray<DiagnosticInfo>.Empty);
    }

    /// <summary>
    /// The forwarders for the module contracts among <paramref name="contracts"/>, the contracts
    /// <paramref name="implementation"/> registers under.
    /// </summary>
    public static Discovery Discover(
        INamedTypeSymbol implementation,
        ImmutableArray<string> contracts,
        ImmutableArray<ITypeSymbol> explicitContracts,
        Location? location) {
        var fmt = SymbolDisplayFormat.FullyQualifiedFormat;
        var candidates = new Dictionary<string, INamedTypeSymbol>(StringComparer.Ordinal);
        foreach (var candidate in explicitContracts.OfType<INamedTypeSymbol>().Concat(implementation.AllInterfaces))
            if (candidate.TypeKind == TypeKind.Interface)
                candidates[candidate.ToDisplayString(fmt)] = candidate;

        var implementationFqn = implementation.ToDisplayString(fmt);
        var forwarders = ImmutableArray.CreateBuilder<Forwarder>();
        var diagnostics = ImmutableArray.CreateBuilder<DiagnosticInfo>();
        foreach (var contractFqn in contracts) {
            if (!candidates.TryGetValue(contractFqn, out var contract) || !IsModuleContract(contract))
                continue;

            var members = new StringBuilder();
            if (RenderMembers(contract, implementationFqn, members) is { } limitation) {
                diagnostics.Add(DiagnosticInfo.Create(
                    ContractCallNotSwitched,
                    location,
                    implementation.ToDisplayString(fmt),
                    contract.ToDisplayString(fmt),
                    limitation));
                continue;
            }

            forwarders.Add(new Forwarder(contractFqn, "ContractCall_" + HintNames.Sanitize(contractFqn),
                members.ToString()));
        }

        return forwarders.Count == 0 && diagnostics.Count == 0
            ? Discovery.None
            : new Discovery(forwarders.ToImmutable(), diagnostics.ToImmutable());
    }

    /// <summary>Whether another module may inject <paramref name="type"/>: whether it is a module contract.</summary>
    public static bool IsModuleContract(INamedTypeSymbol type) {
        if (type.TypeKind != TypeKind.Interface)
            return false;

        var definition = type.OriginalDefinition;
        foreach (var attribute in definition.GetAttributes())
            switch (attribute.AttributeClass?.ToDisplayString()) {
                case ElarionGeneratorConventions.ModuleContractAttribute:
                case ExtensionPointAttribute:
                case RequiredPortAttribute:
                    return true;
            }

        return definition.ContainingAssembly is { } assembly &&
               ModuleMembership.ReadAssemblyModule(assembly) is { IsContracts: true };
    }

    /// <summary>The registration of a forwarded contract: the forwarder while the host tracks module code.</summary>
    public static void AppendRegistration(StringBuilder sb, Forwarder forwarder, string implementationFqn,
        string lifetime) {
        sb.AppendLine("        services.Add(new global::Elarion.Modules.ModuleContractServiceDescriptor(");
        sb.AppendLine($"            typeof({forwarder.ContractFqn}),");
        sb.AppendLine($"            typeof({implementationFqn}),");
        sb.AppendLine("            static sp => sp.GetService<global::Elarion.Abstractions.Modules.ModuleCodeTracking>() is null");
        sb.AppendLine($"                ? (object)sp.GetRequiredService<{implementationFqn}>()");
        sb.AppendLine($"                : new {forwarder.ClassName}(sp.GetRequiredService<{implementationFqn}>()),");
        sb.AppendLine($"            {lifetime}));");
    }

    /// <summary>The forwarder class, nested in the service's registration class.</summary>
    public static void AppendClass(StringBuilder sb, Forwarder forwarder) {
        sb.AppendLine();
        sb.AppendLine("    // Runs each call through the module contract as the implementation's module code (ADR-0172).");
        sb.AppendLine($"    private sealed class {forwarder.ClassName} : {forwarder.ContractFqn}");
        sb.AppendLine("    {");
        sb.AppendLine($"        private readonly {forwarder.ContractFqn} __inner;");
        sb.AppendLine();
        sb.AppendLine($"        public {forwarder.ClassName}({forwarder.ContractFqn} inner)");
        sb.AppendLine("        {");
        sb.AppendLine("            this.__inner = inner;");
        sb.AppendLine("        }");
        sb.Append(forwarder.Members);
        sb.AppendLine("    }");
    }

    // Renders every member of the contract and its base interfaces, or returns why it cannot.
    private static string? RenderMembers(INamedTypeSymbol contract, string implementationFqn, StringBuilder sb) {
        var enter = $"using var __moduleCode = {ModuleCodeEnter}(typeof({implementationFqn}));";
        var seen = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        foreach (var declaring in new[] { contract }.Concat(contract.AllInterfaces)) {
            if (!seen.Add(declaring))
                continue;

            var declaringFqn = declaring.ToDisplayString(TypeFormat);
            var receiver = SymbolEqualityComparer.Default.Equals(declaring, contract)
                ? "this.__inner"
                : $"(({declaringFqn})this.__inner)";
            foreach (var member in declaring.GetMembers()) {
                if (!member.IsAbstract && !member.IsVirtual)
                    continue; // A sealed or static member with a body, a nested type: nothing to implement.

                if (member.IsStatic)
                    return $"'{member.Name}' is a static abstract or virtual member";

                if (member.DeclaredAccessibility != Accessibility.Public)
                    return $"'{member.Name}' is not public";

                var limitation = member switch {
                    IMethodSymbol { MethodKind: MethodKind.Ordinary } method =>
                        RenderMethod(sb, method, declaringFqn, receiver, enter, implementationFqn),
                    IMethodSymbol { MethodKind: MethodKind.PropertyGet or MethodKind.PropertySet
                        or MethodKind.EventAdd or MethodKind.EventRemove } => null,
                    IPropertySymbol property => RenderProperty(sb, property, declaringFqn, receiver, enter),
                    IEventSymbol @event => RenderEvent(sb, @event, declaringFqn, receiver),
                    _ => $"'{member.Name}' is a member the forwarder cannot implement"
                };
                if (limitation is not null)
                    return limitation;
            }
        }

        return null;
    }

    private static string? RenderMethod(StringBuilder sb, IMethodSymbol method, string declaringFqn, string receiver,
        string enter, string implementationFqn) {
        if (method.ExplicitInterfaceImplementations.Length > 0)
            return null; // A derived interface's default body for a base member: the base member is forwarded itself.

        if (method.IsVararg)
            return $"'{method.Name}' takes __arglist";

        if (HasUnsafeType(method.ReturnType) || method.Parameters.Any(static p => HasUnsafeType(p.Type)))
            return $"'{method.Name}' has a pointer in its signature";

        var name = Identifier(method.Name);
        var typeParameters = method.TypeParameters.Length == 0
            ? string.Empty
            : "<" + string.Join(", ", method.TypeParameters.Select(static t => Identifier(t.Name))) + ">";
        var refPrefix = method.ReturnsByRefReadonly ? "ref readonly " : method.ReturnsByRef ? "ref " : string.Empty;
        var returnType = method.ReturnsVoid ? "void" : method.ReturnType.ToDisplayString(TypeFormat);
        var call = $"{receiver}.{name}{typeParameters}({Arguments(method.Parameters)})";

        sb.AppendLine();
        AppendAttributes(sb, method.GetAttributes(), "        ", null);
        AppendAttributes(sb, method.GetReturnTypeAttributes(), "        ", "return: ");
        sb.AppendLine(
            $"        {refPrefix}{returnType} {declaringFqn}.{name}{typeParameters}({Parameters(method.Parameters)}){Constraints(method)}");
        sb.AppendLine("        {");
        sb.AppendLine($"            {enter}");
        if (method.ReturnsVoid)
            sb.AppendLine($"            {call};");
        else if (refPrefix.Length > 0)
            sb.AppendLine($"            return ref {call};");
        else if (AsyncEnumerableElement(method.ReturnType) is { } element)
            sb.AppendLine(
                $"            return new {AsyncEnumerableWrapper}<{element.ToDisplayString(TypeFormat)}>({call}, typeof({implementationFqn}));");
        else
            sb.AppendLine($"            return {call};");
        sb.AppendLine("        }");
        return null;
    }

    private static string? RenderProperty(StringBuilder sb, IPropertySymbol property, string declaringFqn,
        string receiver, string enter) {
        if (property.ExplicitInterfaceImplementations.Length > 0)
            return null;

        if (property.SetMethod is { IsInitOnly: true })
            return $"'{property.Name}' has an init accessor";

        if (HasUnsafeType(property.Type) || property.Parameters.Any(static p => HasUnsafeType(p.Type)))
            return $"'{property.Name}' has a pointer in its signature";

        var refPrefix = property.ReturnsByRefReadonly ? "ref readonly " : property.ReturnsByRef ? "ref " : string.Empty;
        var type = property.Type.ToDisplayString(TypeFormat);
        var target = property.IsIndexer
            ? $"{receiver}[{Arguments(property.Parameters)}]"
            : $"{receiver}.{Identifier(property.Name)}";
        var declaration = property.IsIndexer
            ? $"{declaringFqn}.this[{Parameters(property.Parameters)}]"
            : $"{declaringFqn}.{Identifier(property.Name)}";

        sb.AppendLine();
        AppendAttributes(sb, property.GetAttributes(), "        ", null);
        sb.AppendLine($"        {refPrefix}{type} {declaration}");
        sb.AppendLine("        {");
        if (property.GetMethod is not null) {
            sb.AppendLine("            get");
            sb.AppendLine("            {");
            sb.AppendLine($"                {enter}");
            sb.AppendLine($"                return {(refPrefix.Length > 0 ? "ref " : string.Empty)}{target};");
            sb.AppendLine("            }");
        }

        if (property.SetMethod is not null) {
            sb.AppendLine("            set");
            sb.AppendLine("            {");
            sb.AppendLine($"                {enter}");
            sb.AppendLine($"                {target} = value;");
            sb.AppendLine("            }");
        }

        sb.AppendLine("        }");
        return null;
    }

    // Subscribing runs no module code, so an event is forwarded without entering it.
    private static string? RenderEvent(StringBuilder sb, IEventSymbol @event, string declaringFqn, string receiver) {
        if (@event.ExplicitInterfaceImplementations.Length > 0)
            return null;

        var name = Identifier(@event.Name);
        sb.AppendLine();
        sb.AppendLine($"        event {@event.Type.ToDisplayString(TypeFormat)} {declaringFqn}.{name}");
        sb.AppendLine("        {");
        sb.AppendLine($"            add => {receiver}.{name} += value;");
        sb.AppendLine($"            remove => {receiver}.{name} -= value;");
        sb.AppendLine("        }");
        return null;
    }

    private static string Parameters(ImmutableArray<IParameterSymbol> parameters) {
        return string.Join(", ", parameters.Select(static parameter => {
            var sb = new StringBuilder();
            foreach (var attribute in RepeatedAttributesOf(parameter.GetAttributes()))
                sb.Append('[').Append(attribute).Append("] ");

            if (parameter.ScopedKind != ScopedKind.None && parameter.RefKind != RefKind.Out)
                sb.Append("scoped ");
            if (parameter.IsParams)
                sb.Append("params ");
            sb.Append(parameter.RefKind switch {
                RefKind.Ref => "ref ",
                RefKind.Out => "out ",
                RefKind.In => "in ",
                RefKind.RefReadOnlyParameter => "ref readonly ",
                _ => string.Empty
            });
            sb.Append(parameter.Type.ToDisplayString(TypeFormat)).Append(' ').Append(Identifier(parameter.Name));
            return sb.ToString();
        }));
    }

    private static string Arguments(ImmutableArray<IParameterSymbol> parameters) {
        return string.Join(", ", parameters.Select(static parameter => parameter.RefKind switch {
            RefKind.Ref => "ref ",
            RefKind.Out => "out ",
            RefKind.In or RefKind.RefReadOnlyParameter => "in ",
            _ => string.Empty
        } + Identifier(parameter.Name)));
    }

    // An explicit implementation inherits its constraints, but binds its signature before it knows them, so a T? in it
    // reads as Nullable<T> unless a clause says otherwise: class for a type parameter that is a reference type, default
    // for one that is neither a reference nor a value type. No other constraint may be repeated (CS0460).
    private static string Constraints(IMethodSymbol method) {
        var sb = new StringBuilder();
        foreach (var typeParameter in method.TypeParameters) {
            if (typeParameter.IsValueType ||
                (!MentionsNullable(method.ReturnType, typeParameter) &&
                 !method.Parameters.Any(p => MentionsNullable(p.Type, typeParameter))))
                continue;

            sb.Append(" where ").Append(Identifier(typeParameter.Name))
                .Append(typeParameter.IsReferenceType ? " : class" : " : default");
        }

        return sb.ToString();
    }

    private static bool MentionsNullable(ITypeSymbol type, ITypeParameterSymbol typeParameter) {
        return type switch {
            ITypeParameterSymbol parameter => parameter.NullableAnnotation == NullableAnnotation.Annotated &&
                                              SymbolEqualityComparer.Default.Equals(parameter, typeParameter),
            IArrayTypeSymbol array => MentionsNullable(array.ElementType, typeParameter),
            INamedTypeSymbol named => named.TypeArguments.Any(argument => MentionsNullable(argument, typeParameter)),
            _ => false
        };
    }

    private static void AppendAttributes(StringBuilder sb, ImmutableArray<AttributeData> attributes, string indent,
        string? target) {
        foreach (var attribute in RepeatedAttributesOf(attributes))
            sb.AppendLine($"{indent}[{target}{attribute}]");
    }

    private static IEnumerable<string> RepeatedAttributesOf(ImmutableArray<AttributeData> attributes) {
        foreach (var attribute in attributes)
            if (attribute.AttributeClass is { } type &&
                type.ContainingNamespace?.ToDisplayString() == CodeAnalysisNamespace &&
                RepeatedAttributes.Contains(type.Name) &&
                TryRenderArguments(attribute, out var arguments))
                yield return type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) + arguments;
    }

    private static bool TryRenderArguments(AttributeData attribute, out string arguments) {
        arguments = string.Empty;
        var rendered = new List<string>();
        foreach (var argument in attribute.ConstructorArguments) {
            if (!AttributeArgumentRendering.TryRenderTypedConstant(argument, null,
                    SymbolDisplayFormat.FullyQualifiedFormat, true, out var value))
                return false;

            rendered.Add(value);
        }

        if (rendered.Count > 0)
            arguments = "(" + string.Join(", ", rendered) + ")";
        return true;
    }

    private static ITypeSymbol? AsyncEnumerableElement(ITypeSymbol type) {
        return type is INamedTypeSymbol { IsGenericType: true } named &&
               named.OriginalDefinition.ToDisplayString() == AsyncEnumerableDefinition
            ? named.TypeArguments[0]
            : null;
    }

    private static bool HasUnsafeType(ITypeSymbol type) {
        return type switch {
            IPointerTypeSymbol or IFunctionPointerTypeSymbol => true,
            IArrayTypeSymbol array => HasUnsafeType(array.ElementType),
            INamedTypeSymbol named => named.TypeArguments.Any(HasUnsafeType),
            _ => false
        };
    }

    private static string Identifier(string name) {
        return SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None ? "@" + name : name;
    }
}
