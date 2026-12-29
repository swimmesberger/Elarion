using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Elarion.Generators;

/// <summary>
/// One in-compilation <c>[Service(Scope = …)]</c> fact: a contract (or implementation) FQN and its declared scope, for
/// <see cref="ServiceLifetimeKnowledge"/>.
/// </summary>
internal sealed record ServiceScopeFact(string Fqn, int ScopeValue);

/// <summary>Collects what the application's own <c>[Service]</c> classes say about their lifetime.</summary>
internal static class ServiceScopeFacts {
    /// <summary>Every fact of the compilation, sorted, so an edit elsewhere leaves the value equal.</summary>
    public static IncrementalValueProvider<EquatableArray<ServiceScopeFact>> Collect(
        IncrementalGeneratorInitializationContext context) {
        return context.SyntaxProvider
            .ForAttributeWithMetadataName(
                ServiceContractResolver.ServiceAttributeMetadataName,
                static (node, _) => node is ClassDeclarationSyntax,
                static (ctx, _) => Of(ctx))
            .Collect()
            .Select(static (groups, _) => Flatten(groups))
            .WithTrackingName("ServiceScopeFacts");
    }

    /// <summary>
    /// The scope by FQN. A contract two classes declare with different scopes is left out, so its lifetime is unknown
    /// rather than one of the two.
    /// </summary>
    public static IReadOnlyDictionary<string, int> Map(EquatableArray<ServiceScopeFact> facts) {
        var map = new Dictionary<string, int>(StringComparer.Ordinal);
        var conflicted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var fact in facts) {
            if (conflicted.Contains(fact.Fqn))
                continue;

            if (map.TryGetValue(fact.Fqn, out var existing)) {
                if (existing != fact.ScopeValue) {
                    map.Remove(fact.Fqn);
                    conflicted.Add(fact.Fqn);
                }

                continue;
            }

            map[fact.Fqn] = fact.ScopeValue;
        }

        return map;
    }

    // One [Service] class's lifetime facts: every contract FQN plus its own FQN, with the scope.
    private static EquatableArray<ServiceScopeFact> Of(GeneratorAttributeSyntaxContext ctx) {
        if (ctx.TargetSymbol is not INamedTypeSymbol classSymbol)
            return EquatableArray<ServiceScopeFact>.Empty;

        var serviceAttr = ServiceContractResolver.FindServiceAttribute(classSymbol);
        if (serviceAttr is null)
            return EquatableArray<ServiceScopeFact>.Empty;

        var scope = 0;
        foreach (var named in serviceAttr.NamedArguments)
            if (named.Key == "Scope" && named.Value.Value is int declared)
                scope = declared;

        var fmt = SymbolDisplayFormat.FullyQualifiedFormat;
        var builder = ImmutableArray.CreateBuilder<ServiceScopeFact>();
        foreach (var contract in ServiceContractResolver.ResolveContractFqns(classSymbol, serviceAttr, fmt))
            builder.Add(new ServiceScopeFact(contract, scope));
        builder.Add(new ServiceScopeFact(classSymbol.ToDisplayString(fmt), scope));
        return builder.ToImmutable();
    }

    private static EquatableArray<ServiceScopeFact> Flatten(ImmutableArray<EquatableArray<ServiceScopeFact>> groups) {
        if (groups.IsDefaultOrEmpty)
            return EquatableArray<ServiceScopeFact>.Empty;

        return groups
            .SelectMany(static group => group.AsImmutableArray)
            .Distinct()
            .OrderBy(static fact => fact.Fqn, StringComparer.Ordinal)
            .ThenBy(static fact => fact.ScopeValue)
            .ToImmutableArray();
    }
}
