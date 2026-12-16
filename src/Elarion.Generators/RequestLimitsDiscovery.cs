using Microsoft.CodeAnalysis;

namespace Elarion.Generators;

/// <summary>
/// Reads <c>[RequestLimits]</c> off a handler (ADR-0220), for the HTTP mapping, the operation registration and the
/// handler's error contract, which therefore agree on when a handler has a limit.
/// </summary>
internal static class RequestLimitsDiscovery {
    public const string AttributeMetadataName = "Elarion.Abstractions.RequestLimitsAttribute";

    /// <summary>
    /// The declared limit in bytes: the nearest declaration on the handler or a base type. <see langword="null"/> without
    /// one, and for a value that is no limit, which <see cref="RequestLimitsAnalyzer"/> reports as an error.
    /// </summary>
    public static long? ReadMaxBytes(INamedTypeSymbol handler) {
        for (var current = handler; current is not null; current = current.BaseType)
            foreach (var attribute in current.GetAttributes())
                if (attribute.AttributeClass?.ToDisplayString() == AttributeMetadataName)
                    return MaxBytes(attribute);

        return null;
    }

    /// <summary>The valid limit of one declaration, or <see langword="null"/>.</summary>
    public static long? MaxBytes(AttributeData attribute) {
        foreach (var argument in attribute.NamedArguments)
            if (argument is { Key: "MaxBytes", Value.Value: long value and > 0 })
                return value;

        return null;
    }
}
