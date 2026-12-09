using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Elarion.Generators;

/// <summary>
/// What makes a non-nullable request member optional to send (ADR-0082, ADR-0184): a declared initializer, read from
/// source. The generated JSON metadata publishes it to the schema export (<c>IJsonMemberInitializers</c>), and
/// <see cref="VerifyRequestContract"/> warns about a value-type member the schema lists as required while the
/// serializer accepts it missing.
/// </summary>
internal static class RequestMemberDefaults {
    private const string RequiredAttributeMetadataName = "System.ComponentModel.DataAnnotations.RequiredAttribute";
    private const string JsonRequiredAttributeMetadataName = "System.Text.Json.Serialization.JsonRequiredAttribute";
    private const string JsonIgnoreAttributeMetadataName = "System.Text.Json.Serialization.JsonIgnoreAttribute";
    private const string JsonConstructorAttributeMetadataName = "System.Text.Json.Serialization.JsonConstructorAttribute";

    public static readonly DiagnosticDescriptor RequiredWithoutDefault = new(
        "ELRPC023",
        "Request member is required without the serializer requiring it",
        "Request member '{0}' of handler '{1}' is a non-nullable '{2}' without an initializer, so the schema lists it as "
        + "required, but a caller that leaves it out gets its default value. Give it an initializer (= value) or make it "
        + "nullable to make it optional to send, or mark it 'required' so a call without it is refused.",
        "Elarion.Operations",
        DiagnosticSeverity.Warning,
        true);

    /// <summary>
    /// Whether <paramref name="property"/> is declared with an initializer that states a value (<c>= 50</c>,
    /// <c>= Kind.First</c>, <c>= false</c>, <c>= []</c>); <c>= null</c>, <c>= default</c> and <c>= default(T)</c>, with or
    /// without <c>!</c>, state none. <see langword="null"/> when the declaration is not in source, so it cannot be read.
    /// </summary>
    public static bool? HasInitializer(IPropertySymbol property) {
        var known = false;
        foreach (var reference in property.DeclaringSyntaxReferences) {
            known = true;
            if (reference.GetSyntax() is PropertyDeclarationSyntax { Initializer.Value: { } value }
                && StatesValue(value))
                return true;
        }

        return known ? false : null;
    }

    private static bool StatesValue(ExpressionSyntax expression) {
        while (true)
            switch (expression) {
                case ParenthesizedExpressionSyntax parenthesized:
                    expression = parenthesized.Expression;
                    continue;
                case PostfixUnaryExpressionSyntax postfix when postfix.IsKind(SyntaxKind.SuppressNullableWarningExpression):
                    expression = postfix.Operand;
                    continue;
                case LiteralExpressionSyntax literal:
                    return !literal.IsKind(SyntaxKind.NullLiteralExpression)
                           && !literal.IsKind(SyntaxKind.DefaultLiteralExpression);
                case DefaultExpressionSyntax:
                    return false;
                default:
                    return true;
            }
    }

    /// <summary>
    /// Reports each settable, non-nullable value-type member of the request graph that has no initializer, is not
    /// <c>required</c>, <c>[JsonRequired]</c> or <c>[Required]</c>, and binds no constructor parameter: the schema lists
    /// it as required (ADR-0082) while the serializer binds its default when it is left out.
    /// </summary>
    public static void VerifyRequestContract(
        INamedTypeSymbol handler, ITypeSymbol requestType, Action<DiagnosticInfo> report) {
        Walk(handler, requestType, new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default), report);
    }

    private static void Walk(
        INamedTypeSymbol handler, ITypeSymbol type, HashSet<ITypeSymbol> visited, Action<DiagnosticInfo> report) {
        switch (type) {
            case IArrayTypeSymbol array:
                Walk(handler, array.ElementType, visited, report);
                return;
            case INamedTypeSymbol { IsGenericType: true } generic when IsFrameworkType(generic):
                foreach (var argument in generic.TypeArguments)
                    Walk(handler, argument, visited, report);

                return;
            case not INamedTypeSymbol:
                return;
        }

        var namedType = (INamedTypeSymbol)type;
        if (namedType.SpecialType != SpecialType.None || namedType.TypeKind is TypeKind.Enum or TypeKind.Interface
            || IsFrameworkType(namedType) || !visited.Add(namedType))
            return;

        var bound = ConstructorParameters(namedType);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var current = namedType; current is not null && current.SpecialType != SpecialType.System_Object;
             current = current.BaseType)
            foreach (var member in current.GetMembers()) {
                if (member is not IPropertySymbol {
                        IsStatic: false, IsIndexer: false, DeclaredAccessibility: Accessibility.Public
                    } property
                    || !seen.Add(property.Name)
                    || HasAttribute(property, JsonIgnoreAttributeMetadataName))
                    continue;

                if (RequiredWithoutBeingRequired(property, bound))
                    report(DiagnosticInfo.Create(
                        RequiredWithoutDefault,
                        property.Locations.FirstOrDefault(static l => l.IsInSource) ?? handler.Locations.FirstOrDefault(),
                        $"{namedType.Name}.{property.Name}",
                        handler.ToDisplayString(),
                        property.Type.ToDisplayString()));

                Walk(handler, property.Type, visited, report);
            }
    }

    private static bool RequiredWithoutBeingRequired(IPropertySymbol property, HashSet<string> bound) {
        return property.SetMethod is { DeclaredAccessibility: Accessibility.Public }
               && property.Type.IsValueType
               && property.Type is not INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T }
               && !property.IsRequired
               && !bound.Contains(property.Name)
               && !HasAttribute(property, JsonRequiredAttributeMetadataName)
               && !HasAttribute(property, RequiredAttributeMetadataName)
               && HasInitializer(property) == false;
    }

    // The members System.Text.Json binds to a constructor parameter, which it requires itself unless the parameter has a
    // default: the [JsonConstructor], else none when there is a public parameterless constructor, else the only public one.
    private static HashSet<string> ConstructorParameters(INamedTypeSymbol type) {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var constructors = type.InstanceConstructors;
        var chosen = constructors.FirstOrDefault(static c => HasAttribute(c, JsonConstructorAttributeMetadataName));
        if (chosen is null) {
            var publics = constructors.Where(static c => c.DeclaredAccessibility == Accessibility.Public).ToList();
            if (publics.Any(static c => c.Parameters.Length == 0) || publics.Count != 1) return names;

            chosen = publics[0];
        }

        foreach (var parameter in chosen.Parameters) names.Add(parameter.Name);
        return names;
    }

    private static bool HasAttribute(ISymbol symbol, string metadataName) {
        return symbol.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == metadataName);
    }

    // BCL and framework types are not walked; collections are unwrapped through their type arguments.
    private static bool IsFrameworkType(INamedTypeSymbol type) {
        var ns = type.ContainingNamespace?.ToDisplayString() ?? string.Empty;
        return ns == "System" || ns.StartsWith("System.", StringComparison.Ordinal)
                              || ns.StartsWith("Microsoft.", StringComparison.Ordinal);
    }
}
