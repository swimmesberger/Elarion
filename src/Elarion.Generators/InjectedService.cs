using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Elarion.Generators;

/// <summary>
/// A parameter that generated code fills from the container itself, of a constructor or of a method that says which of its
/// parameters are services: the service's type, the key of <c>[FromKeyedServices]</c> as a C# expression (null without one),
/// and whether the parameter works without the service. It answers what the container would answer for the same parameter
/// of a constructor.
/// </summary>
internal sealed record InjectedService(string TypeFqn, string? Key, bool IsOptional) {
    private const string FromServices = "Elarion.Abstractions.DependencyInjection.FromServicesAttribute";
    // What a project with ASP.NET Core may write instead. As a plain parameter it would be a value the caller has to pass.
    private const string MvcFromServices = "Microsoft.AspNetCore.Mvc.FromServicesAttribute";
    private const string FromKeyedServices = "Microsoft.Extensions.DependencyInjection.FromKeyedServicesAttribute";
    private const string Extensions = "global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions";
    private const string KeyedExtensions = "global::Microsoft.Extensions.DependencyInjection.ServiceProviderKeyedServiceExtensions";

    /// <summary>Reads <paramref name="parameter"/>. Only a default of null makes a service optional; any other is required.</summary>
    public static InjectedService From(IParameterSymbol parameter) {
        return new InjectedService(
            parameter.Type.WithNullableAnnotation(NullableAnnotation.NotAnnotated)
                .ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            KeyAttribute(parameter) is { ConstructorArguments.Length: 1 } attribute ? KeyLiteral(attribute.ConstructorArguments[0]) : null,
            parameter is { HasExplicitDefaultValue: true, ExplicitDefaultValue: null, Type.IsReferenceType: true });
    }

    /// <summary>Whether <c>[FromKeyedServices]</c> is on <paramref name="parameter"/>.</summary>
    public static bool IsKeyed(IParameterSymbol parameter) {
        return KeyAttribute(parameter) is not null;
    }

    /// <summary>
    /// Whether <paramref name="parameter"/> of a method says that it is a service, with <c>[FromServices]</c> or
    /// <c>[FromKeyedServices]</c>.
    /// </summary>
    public static bool IsMarked(IParameterSymbol parameter) {
        foreach (var attribute in parameter.GetAttributes())
            if (attribute.AttributeClass?.ToDisplayString() is FromServices or MvcFromServices or FromKeyedServices)
                return true;

        return false;
    }

    /// <summary>The expression that asks the provider named <paramref name="services"/> for the service.</summary>
    public string Resolve(string services) {
        return (Key, IsOptional) switch {
            (null, false) => $"{Extensions}.GetRequiredService<{TypeFqn}>({services})",
            (null, true) => $"{Extensions}.GetService<{TypeFqn}>({services})",
            (_, false) => $"{KeyedExtensions}.GetRequiredKeyedService<{TypeFqn}>({services}, {Key})",
            (_, true) => $"{KeyedExtensions}.GetKeyedService<{TypeFqn}>({services}, {Key})"
        };
    }

    private static AttributeData? KeyAttribute(IParameterSymbol parameter) {
        foreach (var attribute in parameter.GetAttributes())
            if (attribute.AttributeClass?.ToDisplayString() == FromKeyedServices)
                return attribute;

        return null;
    }

    // The container compares keys with Equals, so a key keeps its type: 1L and an enum's member are not the int 1. A null
    // key, and an attribute without one (the key of the service itself, which an actor and a durable object have not), ask
    // for the service without a key.
    private static string? KeyLiteral(TypedConstant key) {
        if (key.IsNull) return null;

        return key.Kind switch {
            TypedConstantKind.Type => $"typeof({((ITypeSymbol)key.Value!).ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)})",
            TypedConstantKind.Primitive when key.Value is string text => SymbolDisplay.FormatLiteral(text, true),
            TypedConstantKind.Primitive or TypedConstantKind.Enum =>
                $"({key.Type!.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)})({SymbolDisplay.FormatPrimitive(key.Value!, true, false)})",
            _ => null
        };
    }
}
