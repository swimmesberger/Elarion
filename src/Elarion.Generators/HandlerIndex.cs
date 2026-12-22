using System.Collections.Generic;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace Elarion.Generators;

/// <summary>
/// The handlers one assembly declares, by request type, with the responses they answer: what an analyzer asks when it
/// judges a send by the handler it reaches.
/// </summary>
internal sealed class HandlerIndex {
    private const string HandlerMetadataName = "Elarion.Abstractions.IHandler`2";

    private readonly Dictionary<ITypeSymbol, ImmutableArray<ITypeSymbol>> _responses = new(SymbolEqualityComparer.Default);

    private HandlerIndex() {
    }

    /// <summary>Whether a generic handler is among them, which may take any request.</summary>
    public bool HasGenericHandler { get; private set; }

    /// <summary>The responses of the handlers of <paramref name="request"/>; empty when the assembly declares none.</summary>
    public ImmutableArray<ITypeSymbol> ResponsesOf(ITypeSymbol request) {
        return _responses.TryGetValue(request, out var responses) ? responses : ImmutableArray<ITypeSymbol>.Empty;
    }

    /// <summary>
    /// Whether <paramref name="request"/> has no handler the build can see: judged only for a non-generic class or struct
    /// declared in <paramref name="assembly"/>, and only while no generic handler might take it.
    /// </summary>
    public bool Lacks(ITypeSymbol request, IAssemblySymbol assembly) {
        if (HasGenericHandler) return false;
        if (request is not INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Struct, IsAbstract: false, IsGenericType: false })
            return false;
        if (!SymbolEqualityComparer.Default.Equals(request.ContainingAssembly, assembly)) return false;

        return !_responses.ContainsKey(request);
    }

    /// <summary>Reads the handlers <paramref name="assembly"/> declares.</summary>
    public static HandlerIndex Find(Compilation compilation, IAssemblySymbol assembly) {
        var index = new HandlerIndex();
        if (compilation.GetTypeByMetadataName(HandlerMetadataName) is { } handler)
            index.Walk(assembly.GlobalNamespace, handler);
        return index;
    }

    private void Walk(INamespaceOrTypeSymbol container, INamedTypeSymbol handler) {
        foreach (var member in container.GetMembers()) {
            if (member is INamespaceSymbol ns) {
                Walk(ns, handler);
                continue;
            }

            if (member is not INamedTypeSymbol type) continue;

            if (type.TypeKind == TypeKind.Class && !type.IsAbstract)
                foreach (var contract in type.AllInterfaces) {
                    if (!SymbolEqualityComparer.Default.Equals(contract.OriginalDefinition, handler)) continue;

                    var request = contract.TypeArguments[0];
                    if (type.IsGenericType || request is ITypeParameterSymbol) HasGenericHandler = true;
                    else _responses[request] = ResponsesOf(request).Add(contract.TypeArguments[1]);
                }

            Walk(type, handler);
        }
    }
}
