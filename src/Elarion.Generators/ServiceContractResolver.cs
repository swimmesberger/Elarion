using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace Elarion.Generators;

/// <summary>
/// Shared resolution of the service contracts a <c>[Service]</c> class registers under, so the service generator,
/// the variant generator, and the handler generator all agree on the rule without duplicating it: explicit
/// <c>[Service(typeof(...))]</c> types, else the directly-implemented interfaces, else the implementation type
/// itself. <c>[FeatureVariant]</c> is a modifier on <c>[Service]</c>, so it reuses exactly this set.
/// </summary>
internal static class ServiceContractResolver {
    public const string ServiceAttributeMetadataName = "Elarion.Abstractions.ServiceAttribute";

    /// <summary>The class's <c>[Service]</c> attribute, or <see langword="null"/> when it is not a service.</summary>
    public static AttributeData? FindServiceAttribute(INamedTypeSymbol classSymbol) {
        return classSymbol.GetAttributes()
            .FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == ServiceAttributeMetadataName);
    }

    /// <summary>The explicit <c>[Service(typeof(...))]</c> contract symbols (empty when none were supplied).</summary>
    public static ImmutableArray<ITypeSymbol> GetExplicitContracts(AttributeData serviceAttr) {
        if (serviceAttr.ConstructorArguments.Length == 0)
            return ImmutableArray<ITypeSymbol>.Empty;

        var firstArg = serviceAttr.ConstructorArguments[0];
        if (firstArg.Kind != TypedConstantKind.Array)
            return ImmutableArray<ITypeSymbol>.Empty;

        var builder = ImmutableArray.CreateBuilder<ITypeSymbol>();
        foreach (var value in firstArg.Values)
            if (value.Value is ITypeSymbol contract)
                builder.Add(contract);

        return builder.ToImmutable();
    }

    /// <summary>
    /// The fully-qualified contracts the service registers under, in declaration order, de-duplicated: explicit
    /// types if any, else directly-implemented interfaces, else the implementation type itself.
    /// </summary>
    public static ImmutableArray<string> ResolveContractFqns(
        INamedTypeSymbol classSymbol,
        AttributeData serviceAttr,
        SymbolDisplayFormat fmt) {
        var explicitContracts = GetExplicitContracts(serviceAttr);
        if (!explicitContracts.IsEmpty)
            return DistinctPreservingOrder(explicitContracts.Select(c => c.ToDisplayString(fmt)));

        var interfaces = classSymbol.Interfaces.Select(i => i.ToDisplayString(fmt)).ToList();
        if (interfaces.Count == 0)
            return ImmutableArray.Create(classSymbol.ToDisplayString(fmt));

        return DistinctPreservingOrder(interfaces);
    }

    /// <summary>The value of the <c>ServiceScope</c> the attribute declares; scoped, the default, without one.</summary>
    public static int ReadScope(AttributeData serviceAttr) {
        foreach (var named in serviceAttr.NamedArguments)
            if (named.Key == "Scope" && named.Value.Value is int scope)
                return scope;

        return 0;
    }

    /// <summary>Whether <c>[Service(AsSelf = true)]</c> asks for the implementation type to be registered too.</summary>
    public static bool ReadAsSelf(AttributeData serviceAttr) {
        foreach (var named in serviceAttr.NamedArguments)
            if (named.Key == "AsSelf" && named.Value.Value is bool asSelf)
                return asSelf;

        return false;
    }

    /// <summary>
    /// Whether the plain <c>[Service]</c> registration makes the class resolvable as itself: <c>AsSelf</c>, an
    /// explicit contract naming the class, or no contract other than <c>IHostedService</c> (the fallback).
    /// </summary>
    public static bool RegistersSelf(INamedTypeSymbol classSymbol, AttributeData serviceAttr) {
        if (ReadAsSelf(serviceAttr)) return true;

        var fmt = SymbolDisplayFormat.FullyQualifiedFormat;
        var self = classSymbol.ToDisplayString(fmt);
        var contracts = ResolveContractFqns(classSymbol, serviceAttr, fmt)
            .Where(contract => contract != HostedServiceFqn)
            .ToList();
        return contracts.Count == 0 || contracts.Contains(self, StringComparer.Ordinal);
    }

    private const string HostedServiceFqn = "global::Microsoft.Extensions.Hosting.IHostedService";

    public static ImmutableArray<string> DistinctPreservingOrder(IEnumerable<string> contracts) {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = ImmutableArray.CreateBuilder<string>();
        foreach (var contract in contracts)
            if (seen.Add(contract))
                result.Add(contract);

        return result.ToImmutable();
    }
}
