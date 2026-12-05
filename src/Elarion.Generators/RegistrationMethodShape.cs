using Microsoft.CodeAnalysis;

namespace Elarion.Generators;

/// <summary>
/// The one shape of a host-authored registration method whose body a generator fills in
/// (<c>[GenerateContractSetRegistration]</c>, <c>[GenerateKernelServiceRegistration]</c>):
/// <c>static partial IServiceCollection Name(this IServiceCollection services)</c> on a non-generic static partial
/// class, without a hand-written implementation part.
/// </summary>
internal static class RegistrationMethodShape {
    private const string ServiceCollectionFqn =
        "global::Microsoft.Extensions.DependencyInjection.IServiceCollection";

    public static bool IsValid(IMethodSymbol method) {
        return method is {
                   IsStatic: true,
                   IsPartialDefinition: true,
                   PartialImplementationPart: null,
                   IsExtensionMethod: true,
                   Arity: 0,
                   Parameters.Length: 1
               } &&
               IsServiceCollection(method.ReturnType) &&
               IsServiceCollection(method.Parameters[0].Type) &&
               !IsGenericOrNestedInGenericType(method.ContainingType);
    }

    /// <summary>The accessibility keyword the generated implementation part must repeat.</summary>
    public static string AccessibilityKeyword(Accessibility accessibility) {
        return accessibility switch {
            Accessibility.Public => "public",
            Accessibility.Internal => "internal",
            Accessibility.Private => "private",
            Accessibility.ProtectedOrInternal => "protected internal",
            Accessibility.ProtectedAndInternal => "private protected",
            Accessibility.Protected => "protected",
            _ => "internal"
        };
    }

    private static bool IsServiceCollection(ITypeSymbol type) {
        return string.Equals(
            type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            ServiceCollectionFqn,
            StringComparison.Ordinal);
    }

    private static bool IsGenericOrNestedInGenericType(INamedTypeSymbol? type) {
        for (var current = type; current is not null; current = current.ContainingType)
            if (current.TypeParameters.Length > 0)
                return true;

        return false;
    }
}
