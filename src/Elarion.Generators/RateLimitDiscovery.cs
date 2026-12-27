using Microsoft.CodeAnalysis;

namespace Elarion.Generators;

/// <summary>
/// Reads <c>[RateLimit]</c> off a handler (ADR-0286), for its way in, the operation registration, the HTTP mapping, the
/// module's capability uses and the error contract, which therefore agree on when an operation has a policy.
/// </summary>
internal static class RateLimitDiscovery {
    public const string AttributeMetadataName = "Elarion.Abstractions.RateLimitAttribute";

    /// <summary>
    /// The policy named by the nearest declaration on the handler or a base type. <see langword="null"/> without one, and
    /// for an empty name, which <see cref="RateLimitAnalyzer"/> reports as an error.
    /// </summary>
    public static string? ReadPolicy(INamedTypeSymbol handler) {
        for (var current = handler; current is not null; current = current.BaseType)
            foreach (var attribute in current.GetAttributes())
                if (attribute.AttributeClass?.ToDisplayString() == AttributeMetadataName)
                    return Policy(attribute);

        return null;
    }

    /// <summary>The policy of one declaration, or <see langword="null"/> when it names none.</summary>
    public static string? Policy(AttributeData attribute) {
        return attribute.ConstructorArguments.Length > 0 && attribute.ConstructorArguments[0].Value is string policy
                                                         && policy.Trim().Length > 0
            ? policy
            : null;
    }
}
