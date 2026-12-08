using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace Elarion.Generators;

/// <summary>
/// Reads a handler result that declares its own errors (ADR-0170): <c>Result&lt;T, TError1, …&gt;</c>, a C# union of the
/// success value, the declared errors and <c>AppError</c>. The pipeline and the transports keep seeing
/// <c>Result&lt;T&gt;</c>: the generated registration converts the handler's result into it, so every reader of the
/// handler's shape asks <see cref="TryRead"/> for the success type and the cases.
/// </summary>
internal static class ErrorUnionShape {
    public const string DeclaredErrorAttributeMetadataName = "Elarion.Abstractions.DeclaredErrorAttribute";
    private const string AppErrorDisplay = "Elarion.Abstractions.AppError";
    private const string ResultOneMetadataName = "Elarion.Abstractions.Result`1";

    /// <summary>The widest result: six declared errors (<c>Result`7</c>).</summary>
    public const int MaxCases = 6;

    /// <summary>One declared error of a handler's result, as the generated conversion and the error contract need it.</summary>
    /// <param name="Fqn">The case type, fully qualified.</param>
    /// <param name="Code">The code its <c>[DeclaredError]</c> names, or <see langword="null"/> when it carries none.</param>
    /// <param name="Kind">The <c>ErrorKind</c> member name, or <see langword="null"/> when it carries no attribute.</param>
    /// <param name="Message">The attribute's <c>Message</c>, or <see langword="null"/>.</param>
    /// <param name="HasMessageProperty">Whether the type declares a readable instance <c>string Message</c>.</param>
    public sealed record Case(string Fqn, string? Code, string? Kind, string? Message, bool HasMessageProperty);

    /// <summary>Whether <paramref name="type"/> is one of the result types with declared errors.</summary>
    public static bool IsErrorUnion(ITypeSymbol type) {
        return type is INamedTypeSymbol { IsGenericType: true } named
               && named.OriginalDefinition is { Name: "Result", Arity: >= 2 and <= MaxCases + 1 } definition
               && definition.ContainingNamespace?.ToDisplayString() == "Elarion.Abstractions";
    }

    /// <summary>
    /// Reads the success type and the case types of <paramref name="response"/>; <see langword="false"/> when it is not a
    /// result with declared errors.
    /// </summary>
    public static bool TryRead(ITypeSymbol response, out ITypeSymbol value, out ImmutableArray<ITypeSymbol> cases) {
        if (!IsErrorUnion(response)) {
            value = null!;
            cases = default;
            return false;
        }

        var named = (INamedTypeSymbol)response;
        value = named.TypeArguments[0];
        cases = named.TypeArguments.RemoveAt(0);
        return true;
    }

    /// <summary>
    /// The response type the pipeline sees: <c>Result&lt;T&gt;</c> for a result with declared errors, the response itself
    /// otherwise. <see langword="null"/> when the compilation cannot construct it.
    /// </summary>
    public static ITypeSymbol PipelineResponse(ITypeSymbol response, Compilation compilation) {
        if (!TryRead(response, out var value, out _)
            || compilation.GetTypeByMetadataName(ResultOneMetadataName) is not { } resultOne)
            return response;

        return resultOne.Construct(value);
    }

    /// <summary>Reads what the generator needs of one case type.</summary>
    public static Case ReadCase(ITypeSymbol type) {
        var fqn = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var attribute = type.GetAttributes().FirstOrDefault(static candidate =>
            candidate.AttributeClass?.ToDisplayString() == DeclaredErrorAttributeMetadataName);
        if (attribute is null || attribute.ConstructorArguments.Length != 2
                              || attribute.ConstructorArguments[0].Value is not string code
                              || attribute.ConstructorArguments[1].Type is not INamedTypeSymbol kindType)
            return new Case(fqn, null, null, null, HasMessageProperty(type));

        var kindValue = attribute.ConstructorArguments[1].Value;
        var kind = kindType.GetMembers().OfType<IFieldSymbol>()
            .FirstOrDefault(field => field.HasConstantValue && Equals(field.ConstantValue, kindValue))?.Name;
        string? message = null;
        foreach (var argument in attribute.NamedArguments)
            if (argument.Key == "Message" && argument.Value.Value is string text)
                message = text;

        return new Case(fqn, code, kind, message, HasMessageProperty(type));
    }

    /// <summary>Whether a case's type is <c>AppError</c>, which every result holds as its open case already.</summary>
    public static bool IsAppError(ITypeSymbol type) {
        return type.ToDisplayString() == AppErrorDisplay;
    }

    private static bool HasMessageProperty(ITypeSymbol type) {
        for (var current = type; current is not null; current = current.BaseType)
            foreach (var member in current.GetMembers("Message"))
                if (member is IPropertySymbol {
                        IsStatic: false, DeclaredAccessibility: Accessibility.Public,
                        Type.SpecialType: SpecialType.System_String, GetMethod: not null
                    })
                    return true;

        return false;
    }

    /// <summary>The message a case gets when it names none, per kind; mirrored in the published reference.</summary>
    public static string DefaultMessage(string kind) {
        return kind switch {
            "Validation" => "The request is not valid.",
            "NotFound" => "The resource was not found.",
            "Conflict" => "The request conflicts with the current state.",
            "Forbidden" => "The operation is not allowed.",
            "Unauthorized" => "Authentication is required.",
            "BusinessRule" => "A business rule refused the request.",
            _ => "The operation failed."
        };
    }

    /// <summary>The error declarations a handler's cases contribute to its contract; cases without a valid declaration are skipped.</summary>
    public static IEnumerable<ErrorContractDiscovery.ErrorDeclaration> Declarations(ImmutableArray<ITypeSymbol> cases) {
        foreach (var type in cases) {
            var declared = ReadCase(type);
            if (declared is { Code: { } code, Kind: { } kind } && kind != "DecisionRequired"
                                                             && ErrorContractDiscovery.IsValidCode(code))
                yield return new ErrorContractDiscovery.ErrorDeclaration(code, kind, declared.Fqn);
        }
    }
}
