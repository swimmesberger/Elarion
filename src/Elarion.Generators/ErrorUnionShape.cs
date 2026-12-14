using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace Elarion.Generators;

/// <summary>
/// Reads a handler result that declares its own errors (ADR-0170): <c>Result&lt;T, TError1, …&gt;</c>, a C# union of the
/// success value, the declared errors and <c>AppError</c>. The transports, the schema and the handler's metadata keep
/// seeing <c>Result&lt;T&gt;</c>, and the pipeline carries the handler's own result (ADR-0210), so every reader of the
/// handler's shape asks <see cref="TryRead"/> for the success type and the cases.
/// </summary>
internal static class ErrorUnionShape {
    public const string DeclaredErrorAttributeMetadataName = "Elarion.Abstractions.DeclaredErrorAttribute";
    private const string AppErrorDisplay = "Elarion.Abstractions.AppError";
    private const string ResultOneMetadataName = "Elarion.Abstractions.Result`1";

    /// <summary>The widest result: six declared errors (<c>Result`7</c>).</summary>
    public const int MaxCases = 6;

    /// <summary>One declared error of a handler's result, as the registration and the error contract need it.</summary>
    /// <param name="Fqn">The case type, fully qualified.</param>
    /// <param name="Code">The code its <c>[DeclaredError]</c> names, or <see langword="null"/> when it carries none.</param>
    /// <param name="Kind">The <c>ErrorKind</c> member name, or <see langword="null"/> when it carries no attribute.</param>
    public sealed record Case(string Fqn, string? Code, string? Kind);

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
    /// The response type the transports see: <c>Result&lt;T&gt;</c> for a result with declared errors, the response
    /// itself otherwise, also when the compilation cannot construct <c>Result&lt;T&gt;</c>.
    /// </summary>
    public static ITypeSymbol TransportResponse(ITypeSymbol response, Compilation compilation) {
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
            return new Case(fqn, null, null);

        var kindValue = attribute.ConstructorArguments[1].Value;
        var kind = kindType.GetMembers().OfType<IFieldSymbol>()
            .FirstOrDefault(field => field.HasConstantValue && Equals(field.ConstantValue, kindValue))?.Name;
        return new Case(fqn, code, kind);
    }

    /// <summary>Whether a case's type is <c>AppError</c>, which every result holds as its open case already.</summary>
    public static bool IsAppError(ITypeSymbol type) {
        return type.ToDisplayString() == AppErrorDisplay;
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
