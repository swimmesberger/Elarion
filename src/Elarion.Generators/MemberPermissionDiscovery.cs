using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Elarion.Generators;

/// <summary>
/// Shared discovery of <c>[RequirePermissionFor(member, verb)]</c> (member-scoped permissions, ADR-0121) on a handler and
/// its base types, used by the handler and stream registration generators (the enforced binding, with diagnostics) and by
/// <see cref="RpcMethodEmission"/> (the client metadata the schema exports, without them), so what is enforced and what
/// is exported are read by the same code and cannot disagree.
/// </summary>
/// <remarks>
/// The member is a compile-checked path on the request (ADR-0012), its type an enum (or nullable enum) whose every
/// member names its resource with <c>[PermissionResource]</c>. <c>AnyOf</c> entries are kept as C# expressions: a string
/// constant as a literal, and <c>ElarionPermissions.Resource.Verb</c> of the current compilation — which another
/// generator emits, so it does not bind here — as a reference to that constant, prefixed with
/// <see cref="CatalogPlaceholder"/> until the caller knows the namespace the catalog is emitted into
/// (<see cref="ResolveCatalog"/>).
/// </remarks>
internal static class MemberPermissionDiscovery {
    public const string AttributeMetadataName = "Elarion.Abstractions.Authorization.RequirePermissionForAttribute";

    private const string PermissionResourceAttributeMetadataName =
        "Elarion.Abstractions.Authorization.PermissionResourceAttribute";

    private const string AnyOfPropertyName = "AnyOf";

    /// <summary>Stands for the generated <c>ElarionPermissions</c> class in an <c>AnyOf</c> expression.</summary>
    public const string CatalogPlaceholder = "{ElarionPermissions}";

    private const string GeneratedPermissionCatalogName = "ElarionPermissions";

    /// <summary>One enum member and the composed permission it requires.</summary>
    public sealed record PermissionValue(string EnumMember, string Permission);

    /// <summary>
    /// One <c>[RequirePermissionFor]</c>: the member path as declared (CLR names, dotted), the C# expression reading it
    /// from a request named <c>__r</c> (null-conditional after every member that can be null), the enum type, the
    /// permission of each enum member in declaration order, and the <c>AnyOf</c> expressions.
    /// </summary>
    public sealed record Requirement(
        string Member,
        string Access,
        string EnumTypeFqn,
        EquatableArray<PermissionValue> Values,
        EquatableArray<string> AnyOf);

    internal static readonly DiagnosticDescriptor MemberNotFound = new(
        "ELAUTH007",
        "[RequirePermissionFor] member does not resolve",
        "Handler '{0}' declares [RequirePermissionFor] with member '{1}', which does not resolve to a public property on "
        + "request type '{2}'; use nameof(Request.Member) or a dotted path of existing properties",
        "Elarion.Abstractions.Authorization",
        DiagnosticSeverity.Error,
        true);

    internal static readonly DiagnosticDescriptor MemberNotEnum = new(
        "ELAUTH008",
        "[RequirePermissionFor] member is not an enum",
        "Handler '{0}' declares [RequirePermissionFor] with member '{1}' of type '{2}'; the member must be an enum (or a "
        + "nullable enum) whose members name their resource with [PermissionResource]",
        "Elarion.Abstractions.Authorization",
        DiagnosticSeverity.Error,
        true);

    internal static readonly DiagnosticDescriptor EnumValueUnmapped = new(
        "ELAUTH009",
        "Enum value has no permission resource",
        "Handler '{0}' declares [RequirePermissionFor] with member '{1}', but enum value '{2}' has no [PermissionResource]; "
        + "name the resource of every value, so no value reaches the handler without a decision about its permission",
        "Elarion.Abstractions.Authorization",
        DiagnosticSeverity.Error,
        true);

    // An argument no generator can read would drop the check or check another permission: ELAUTH010, never a skip.
    // Shared by [RequirePermission], whose catalog entry, schema entry or topic requirement would be dropped with it.
    internal static readonly DiagnosticDescriptor ArgumentUnreadable = new(
        "ELAUTH010",
        "Permission requirement argument cannot be read",
        "'{0}' declares {1} with a member, resource, verb or AnyOf permission the generator cannot read, so it cannot "
        + "apply the check; write the member with nameof, the resource and the verb as literals or constants declared "
        + "in source, and each AnyOf permission as one of these or as ElarionPermissions.Resource.Verb",
        "Elarion.Abstractions.Authorization",
        DiagnosticSeverity.Error,
        true);

    /// <summary>Whether the handler or a base type declares a <c>[RequirePermissionFor]</c>.</summary>
    public static bool IsDeclared(INamedTypeSymbol handler) {
        for (var current = handler; current is not null; current = current.BaseType)
            foreach (var attribute in current.GetAttributes())
                if (attribute.AttributeClass?.ToDisplayString() == AttributeMetadataName)
                    return true;

        return false;
    }

    /// <summary>
    /// Reads every <c>[RequirePermissionFor]</c> on <paramref name="handler"/> and its base types (most-derived first,
    /// declaration order within a type). A declaration that does not resolve is reported through
    /// <paramref name="report"/> (when given) and left out; the build then fails, so it is never silently skipped.
    /// </summary>
    public static EquatableArray<Requirement> Read(
        INamedTypeSymbol handler,
        ITypeSymbol requestType,
        Compilation compilation,
        Action<DiagnosticInfo>? report) {
        var builder = ImmutableArray.CreateBuilder<Requirement>();
        var handlerName = handler.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        for (var current = handler; current is not null; current = current.BaseType)
            foreach (var attribute in current.GetAttributes()) {
                if (attribute.AttributeClass?.ToDisplayString() != AttributeMetadataName)
                    continue;

                var location = attribute.ApplicationSyntaxReference?.GetSyntax().GetLocation()
                               ?? handler.Locations.FirstOrDefault();
                if (ReadArguments(attribute, compilation) is not { } arguments
                    || NormalizePath(arguments.First) is not { } member) {
                    report?.Invoke(DiagnosticInfo.Create(ArgumentUnreadable, location, handlerName,
                        "[RequirePermissionFor]"));
                    continue;
                }

                var (_, verb, anyOf) = arguments;
                if (Resolve(requestType, member) is not { } resolved) {
                    report?.Invoke(DiagnosticInfo.Create(MemberNotFound, location, handlerName, member,
                        requestType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)));
                    continue;
                }

                var (access, memberType) = resolved;

                var enumType = Unwrap(memberType);
                if (enumType is not INamedTypeSymbol { TypeKind: TypeKind.Enum } enumSymbol) {
                    report?.Invoke(DiagnosticInfo.Create(MemberNotEnum, location, handlerName, member,
                        memberType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)));
                    continue;
                }

                if (ReadValues(enumSymbol, verb, handlerName, member, location, report) is not { } values)
                    continue;

                builder.Add(new Requirement(member, access,
                    enumSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), values, anyOf));
            }

        return builder.ToImmutable();
    }

    /// <summary>
    /// Replaces <see cref="CatalogPlaceholder"/> in an <c>AnyOf</c> expression with the generated catalog of the
    /// compilation whose root namespace is <paramref name="rootNamespace"/>.
    /// </summary>
    public static string ResolveCatalog(string expression, string rootNamespace) {
        if (!expression.StartsWith(CatalogPlaceholder, StringComparison.Ordinal))
            return expression;

        var prefix = rootNamespace.Length == 0 ? "global::" : "global::" + rootNamespace + ".";
        return prefix + GeneratedPermissionCatalogName + expression.Substring(CatalogPlaceholder.Length);
    }

    /// <summary>
    /// <c>ElarionPermissions.Payments.Read</c> (the catalog optionally qualified) as <c>"Payments.Read"</c>, the member of
    /// the generated catalog it names; null for any other expression. A name the catalog does not have fails to compile in
    /// the attribute itself, so a reference built from it cannot hide a typo.
    /// </summary>
    public static string? ReadCatalogMember(ExpressionSyntax expression) {
        if (expression is not MemberAccessExpressionSyntax {
                Name: IdentifierNameSyntax verb,
                Expression: MemberAccessExpressionSyntax { Name: IdentifierNameSyntax resource } catalogAccess
            })
            return null;

        var catalog = catalogAccess.Expression switch {
            IdentifierNameSyntax name => name.Identifier.ValueText,
            MemberAccessExpressionSyntax { Name: IdentifierNameSyntax name } => name.Identifier.ValueText,
            AliasQualifiedNameSyntax { Name: IdentifierNameSyntax name } => name.Identifier.ValueText,
            _ => null
        };
        return string.Equals(catalog, GeneratedPermissionCatalogName, StringComparison.Ordinal)
            ? resource.Identifier.Text + "." + verb.Identifier.Text
            : null;
    }

    /// <summary>
    /// The arguments of an attribute shaped <c>(string, string verb) { string[]? AnyOf }</c> —
    /// <c>[RequirePermissionFor(member, verb)]</c> and <c>[RequirePermission(resource, verb)]</c>: both constructor
    /// arguments, and the distinct <c>AnyOf</c> permissions as C# expressions (<see cref="ResolveCatalog"/>). Null when
    /// one cannot be read or is blank.
    /// </summary>
    public static (string First, string Verb, EquatableArray<string> AnyOf)? ReadArguments(
        AttributeData attribute, Compilation compilation) {
        // An AnyOf entry naming the generated catalog of this compilation does not bind (AttributeBinding), and Roslyn
        // may then leave the constructor unresolved too, so every argument is read from the syntax.
        if (AttributeBinding.HasUnboundArgument(attribute))
            return ReadArgumentsFromSyntax(attribute, compilation);

        var constructorArguments = attribute.ConstructorArguments;
        if (constructorArguments.Length != 2)
            return null;

        var anyOf = new List<string>();
        foreach (var named in attribute.NamedArguments) {
            if (named.Key != AnyOfPropertyName || named.Value.IsNull)
                continue;

            foreach (var value in named.Value.Values) {
                if (value.Value is not string alternative || string.IsNullOrWhiteSpace(alternative))
                    return null;

                anyOf.Add(SourceLiterals.String(alternative));
            }
        }

        return Arguments(constructorArguments[0].Value, constructorArguments[1].Value, anyOf);
    }

    private static (string First, string Verb, EquatableArray<string> AnyOf)? ReadArgumentsFromSyntax(
        AttributeData attribute, Compilation compilation) {
        if (attribute.ApplicationSyntaxReference?.GetSyntax() is not AttributeSyntax syntax)
            return null;

        var model = compilation.GetSemanticModel(syntax.SyntaxTree);
        var arguments = syntax.ArgumentList?.Arguments ?? default;
        var positional = arguments.Where(static argument => argument.NameEquals is null).ToList();
        if (positional.Count != 2)
            return null;

        // The constructor did not bind, so an argument written with its name (verb: …) is matched by that name.
        if (positional[0].NameColon?.Name.Identifier.ValueText == "verb")
            positional.Reverse();

        var anyOf = new List<string>();
        foreach (var argument in arguments) {
            if (argument.NameEquals?.Name.Identifier.ValueText != AnyOfPropertyName)
                continue;

            if (ArrayElements(argument.Expression) is not { } elements)
                return null;

            foreach (var element in elements)
                if (model.GetConstantValue(element) is { HasValue: true, Value: string alternative }
                    && !string.IsNullOrWhiteSpace(alternative))
                    anyOf.Add(SourceLiterals.String(alternative));
                else if (ReadCatalogMember(element) is { } catalogMember)
                    anyOf.Add(CatalogPlaceholder + "." + catalogMember);
                else
                    return null;
        }

        return Arguments(
            model.GetConstantValue(positional[0].Expression).Value,
            model.GetConstantValue(positional[1].Expression).Value,
            anyOf);
    }

    private static (string First, string Verb, EquatableArray<string> AnyOf)? Arguments(
        object? first, object? verb, List<string> anyOf) {
        return first is string firstText && !string.IsNullOrWhiteSpace(firstText)
               && verb is string verbText && !string.IsNullOrWhiteSpace(verbText)
            ? (firstText, verbText, anyOf.Distinct(StringComparer.Ordinal).ToEquatableArray())
            : null;
    }

    // The member path without spaces around its segments; null when a segment is blank.
    private static string? NormalizePath(string member) {
        var segments = member.Split('.').Select(static segment => segment.Trim()).ToArray();
        return segments.Any(static segment => segment.Length == 0) ? null : string.Join(".", segments);
    }

    // The elements of an array written in an attribute: a collection expression or an array creation.
    private static List<ExpressionSyntax>? ArrayElements(ExpressionSyntax expression) {
        return expression switch {
            CollectionExpressionSyntax collection when collection.Elements.All(static e => e is ExpressionElementSyntax) =>
                collection.Elements.Cast<ExpressionElementSyntax>().Select(static e => e.Expression).ToList(),
            ImplicitArrayCreationExpressionSyntax implicitArray => implicitArray.Initializer.Expressions.ToList(),
            ArrayCreationExpressionSyntax { Initializer: { } initializer } => initializer.Expressions.ToList(),
            _ => null
        };
    }

    // The access expression over a request named __r and the member's type; null when a segment names no public
    // instance property. After a member that can be null (a reference type or Nullable<T>) the access continues with
    // ?., so a null on the way reads as a null member instead of throwing.
    private static (string Access, ITypeSymbol Type)? Resolve(ITypeSymbol requestType, string member) {
        var access = new System.Text.StringBuilder("__r");
        var current = requestType;
        var canBeNull = false;
        foreach (var segment in member.Split('.')) {
            if (FindPublicInstanceProperty(Unwrap(current), segment) is not { } property)
                return null;

            access.Append(canBeNull ? "?." : ".").Append(EscapeIdentifier(property.Name));
            current = property.Type;
            canBeNull = current.IsReferenceType || IsNullableValue(current);
        }

        return (access.ToString(), current);
    }

    private static EquatableArray<PermissionValue>? ReadValues(
        INamedTypeSymbol enumType,
        string verb,
        string handlerName,
        string member,
        Location? location,
        Action<DiagnosticInfo>? report) {
        var values = ImmutableArray.CreateBuilder<PermissionValue>();
        var complete = true;
        // An alias (a member with the value of an earlier one) is the same value on the wire and in a switch: the member
        // declared first decides, so an alias needs no resource of its own.
        var seen = new HashSet<object?>();
        foreach (var field in enumType.GetMembers().OfType<IFieldSymbol>()) {
            if (!field.HasConstantValue || !seen.Add(field.ConstantValue))
                continue;

            var resourceAttribute = field.GetAttributes().FirstOrDefault(static attribute =>
                attribute.AttributeClass?.ToDisplayString() == PermissionResourceAttributeMetadataName);
            if (resourceAttribute is null) {
                report?.Invoke(DiagnosticInfo.Create(EnumValueUnmapped, location, handlerName, member,
                    enumType.Name + "." + field.Name));
                complete = false;
                continue;
            }

            if (AttributeBinding.HasUnboundArgument(resourceAttribute)
                || resourceAttribute.ConstructorArguments.Length != 1
                || resourceAttribute.ConstructorArguments[0].Value is not string resource
                || string.IsNullOrWhiteSpace(resource)) {
                report?.Invoke(DiagnosticInfo.Create(ArgumentUnreadable, location, handlerName,
                    "[RequirePermissionFor]"));
                complete = false;
                continue;
            }

            values.Add(new PermissionValue(field.Name, resource + PermissionDiscovery.Separator + verb));
        }

        return complete ? values.ToImmutable().ToEquatableArray() : null;
    }

    private static IPropertySymbol? FindPublicInstanceProperty(ITypeSymbol type, string name) {
        for (var current = type; current is not null; current = current.BaseType)
            foreach (var candidate in current.GetMembers(name))
                if (candidate is IPropertySymbol {
                        IsStatic: false,
                        IsIndexer: false,
                        DeclaredAccessibility: Accessibility.Public,
                        GetMethod.DeclaredAccessibility: Accessibility.Public
                    } property)
                    return property;

        return null;
    }

    private static ITypeSymbol Unwrap(ITypeSymbol type) {
        return IsNullableValue(type) ? ((INamedTypeSymbol)type).TypeArguments[0] : type;
    }

    private static bool IsNullableValue(ITypeSymbol type) {
        return type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T };
    }

    private static string EscapeIdentifier(string identifier) {
        return Microsoft.CodeAnalysis.CSharp.SyntaxFacts.GetKeywordKind(identifier) ==
               Microsoft.CodeAnalysis.CSharp.SyntaxKind.None
            ? identifier
            : "@" + identifier;
    }
}
