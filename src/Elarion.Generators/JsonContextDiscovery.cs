using Microsoft.CodeAnalysis;

namespace Elarion.Generators;

/// <summary>
/// Which <c>JsonSerializerContext</c> classes a module owns (ADR-0149): one rule shared by
/// <see cref="ModuleDefaultServicesGenerator"/>, which registers them, and <see cref="JsonContextCoverageAnalyzer"/>,
/// which counts what they cover, so the two cannot disagree about what is registered.
/// </summary>
/// <remarks>
/// A context is discovered when System.Text.Json's generator gives it a static <c>Default</c> instance (a partial,
/// non-generic, non-abstract class deriving from <c>JsonSerializerContext</c> that lists at least one type with
/// <c>[JsonSerializable]</c>), when the module's generated services class can name it (it and every type containing it
/// are public or internal), and when it belongs to a module by the membership rule of ADR-0140: its namespace lies
/// under the module's <c>[AppModule]</c> namespace, or its assembly is a part of the module. A context in a
/// <c>[assembly: ModuleContracts]</c> assembly is not discovered: that assembly bundles no generator, and the
/// assemblies that reference it do not scan its types.
/// </remarks>
internal static class JsonContextDiscovery {
    public const string JsonSerializableAttribute = "System.Text.Json.Serialization.JsonSerializableAttribute";

    public const string JsonSerializerContext = "System.Text.Json.Serialization.JsonSerializerContext";

    /// <summary>A discovered context: its namespace (for the module match) and its fully qualified name.</summary>
    public sealed record Context(string Namespace, string TypeFqn);

    /// <summary>
    /// Reads a class carrying <c>[JsonSerializable]</c> into a <see cref="Context"/>, or <see langword="null"/> when it
    /// is no context the module's registration can name.
    /// </summary>
    public static Context? Create(ISymbol symbol) {
        return symbol is INamedTypeSymbol type && IsDiscoverable(type)
            ? new Context(NamespaceOf(type), type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))
            : null;
    }

    /// <summary>Whether <paramref name="type"/> is a context the module's generated registration can name.</summary>
    public static bool IsDiscoverable(INamedTypeSymbol type) {
        if (type.TypeKind != TypeKind.Class || type.IsAbstract || type.IsStatic || !IsPartial(type) ||
            !DerivesFromContext(type) || !HasSerializable(type))
            return false;

        for (var current = type; current is not null; current = current.ContainingType)
            if (current.IsGenericType ||
                current.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal))
                return false;

        return true;
    }

    /// <summary>The namespace of <paramref name="type"/>, empty for the global namespace.</summary>
    public static string NamespaceOf(ITypeSymbol type) {
        return type.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() : string.Empty;
    }

    private static bool DerivesFromContext(INamedTypeSymbol type) {
        for (var current = type.BaseType; current is not null; current = current.BaseType)
            if (current.ToDisplayString() == JsonSerializerContext)
                return true;

        return false;
    }

    private static bool HasSerializable(INamedTypeSymbol type) {
        foreach (var attribute in type.GetAttributes())
            if (attribute.AttributeClass?.ToDisplayString() == JsonSerializableAttribute)
                return true;

        return false;
    }

    private static bool IsPartial(INamedTypeSymbol type) {
        foreach (var reference in type.DeclaringSyntaxReferences)
            if (reference.GetSyntax() is Microsoft.CodeAnalysis.CSharp.Syntax.TypeDeclarationSyntax declaration)
                foreach (var modifier in declaration.Modifiers)
                    if (modifier.Text == "partial")
                        return true;

        return false;
    }
}
