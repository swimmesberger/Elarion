using System.Collections.Immutable;
using System.Text;
using Elarion.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Elarion.Abstractions.Generators;

/// <summary>
/// Writes what a declared error says about itself (ADR-0210): for every type marked <c>[DeclaredError(code, kind)]</c>
/// a partial declaration that implements <c>IDeclaredError&lt;TSelf&gt;</c>, with the code and the kind from the
/// attribute and the message from the type's own <c>Message</c> property, else the attribute's, else a sentence for
/// the kind. A result with declared errors reads these members, so no handler needs a conversion of its own.
/// </summary>
/// <remarks>
/// It is the one generator the <c>Elarion.Abstractions</c> package bundles, so a contract assembly, which references
/// the contracts only, gets it. It reads nothing but the attribute and writes nothing for an assembly without one.
/// </remarks>
[Generator]
public sealed class DeclaredErrorGenerator : IIncrementalGenerator {
    private const string AttributeMetadataName = "Elarion.Abstractions.DeclaredErrorAttribute";
    private const string InterfaceName = "global::Elarion.Abstractions.IDeclaredError";
    private const string ErrorKindName = "global::Elarion.Abstractions.ErrorKind";

    internal static readonly DiagnosticDescriptor DeclaredErrorInvalidDescriptor = new(
        "ELRPC020",
        "Declared error cannot be used",
        "The [DeclaredError] of '{0}' {1}",
        "Elarion.Operations",
        DiagnosticSeverity.Error,
        true);

    internal static readonly DiagnosticDescriptor DeclaredErrorNotPartialDescriptor = new(
        "ELRPC031",
        "Declared error is not partial",
        "Declared error '{0}' needs its code and kind written as members of the type, but '{1}' is not partial; add "
        + "the partial modifier to '{1}'",
        "Elarion.Operations",
        DiagnosticSeverity.Error,
        true);

    internal static readonly DiagnosticDescriptor DeclaredErrorNotSealedDescriptor = new(
        "ELRPC033",
        "Declared error is not sealed",
        "Declared error '{0}' is a class that is not sealed, so a type derived from it would be read as this case; add "
        + "the sealed modifier",
        "Elarion.Operations",
        DiagnosticSeverity.Error,
        true);

    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context) {
        var errors = context.SyntaxProvider.ForAttributeWithMetadataName(
                AttributeMetadataName,
                static (node, _) => node is TypeDeclarationSyntax,
                static (ctx, _) => Read(ctx))
            .WithTrackingName(TrackingNames.DeclaredErrors);

        context.RegisterSourceOutput(errors, static (spc, error) => {
            foreach (var diagnostic in error.Diagnostics)
                spc.ReportDiagnostic(diagnostic.ToDiagnostic());

            if (error.Code is not null)
                spc.AddSource(error.HintName, Emit(error));
        });
    }

    /// <summary>The names of the tracked pipeline steps, for the incremental cache tests.</summary>
    public static class TrackingNames {
        /// <summary>One value per declared error type.</summary>
        public const string DeclaredErrors = nameof(DeclaredErrors);
    }

    // One declared error. Code is null when nothing can be written for the type: its attribute did not bind, or the
    // type or a type that contains it is not partial.
    private sealed record DeclaredError(
        string HintName,
        string? Namespace,
        EquatableArray<string> Containers,
        string Declaration,
        string Self,
        string? Code,
        string Kind,
        string Message,
        MessageSource MessageSource,
        EquatableArray<DiagnosticInfo> Diagnostics);

    private enum MessageSource {
        // The attribute's Message, or the sentence for the kind.
        Fixed,

        // The type's own public Message property.
        Property,

        // The type's own public Message property, which may be null: the fixed message stands in.
        NullableProperty
    }

    private static DeclaredError Read(GeneratorAttributeSyntaxContext ctx) {
        var type = (INamedTypeSymbol)ctx.TargetSymbol;
        var declaration = (TypeDeclarationSyntax)ctx.TargetNode;
        var display = type.ToDisplayString();
        var diagnostics = ImmutableArray.CreateBuilder<DiagnosticInfo>();
        var attribute = ctx.Attributes[0];
        var attributeLocation = attribute.ApplicationSyntaxReference?.GetSyntax().GetLocation()
                                ?? declaration.Identifier.GetLocation();

        string? code = null;
        var kind = $"{ErrorKindName}.Internal";
        var kindName = "Internal";
        if (attribute.ConstructorArguments.Length == 2
            && attribute.ConstructorArguments[0].Value is string declaredCode
            && attribute.ConstructorArguments[1] is { Type: INamedTypeSymbol kindType, Value: { } kindValue }) {
            code = declaredCode;
            var member = kindType.GetMembers().OfType<IFieldSymbol>()
                .FirstOrDefault(field => field.HasConstantValue && Equals(field.ConstantValue, kindValue));
            kindName = member?.Name ?? "";
            kind = member is null
                ? $"({ErrorKindName})({SymbolDisplay.FormatPrimitive(kindValue, false, false)})"
                : $"{ErrorKindName}.{member.Name}";

            if (!ErrorCodeFormat.IsValid(declaredCode))
                diagnostics.Add(DiagnosticInfo.Create(
                    DeclaredErrorInvalidDescriptor, attributeLocation, display,
                    $"names the code '{declaredCode}', which is not valid: {ErrorCodeFormat.Rule}"));
            else if (kindName == "DecisionRequired")
                diagnostics.Add(DiagnosticInfo.Create(
                    DeclaredErrorInvalidDescriptor, attributeLocation, display,
                    "names the kind DecisionRequired, which [RequiresDecision] declares, because its answers shape the "
                    + "request"));
        }

        // The members are written in a second declaration of the type, which the compiler accepts only when every
        // declaration of the type, and of each type around it, is partial.
        var containers = ImmutableArray.CreateBuilder<string>();
        for (SyntaxNode? node = declaration; node is TypeDeclarationSyntax current; node = node.Parent) {
            if (!current.Modifiers.Any(SyntaxKind.PartialKeyword)) {
                diagnostics.Add(DiagnosticInfo.Create(
                    DeclaredErrorNotPartialDescriptor, current.Identifier.GetLocation(), display,
                    current.Identifier.ValueText));
                code = null;
            }

            if (current != declaration)
                containers.Insert(0, PartialDeclaration(current));
        }

        // A result finds the case of an error by the type it is given as. A derived error handed over as its base
        // would be the base's case, with the base's code, and no switch would reach the arm of the derived one.
        if (type is { TypeKind: TypeKind.Class, IsSealed: false })
            diagnostics.Add(DiagnosticInfo.Create(
                DeclaredErrorNotSealedDescriptor, declaration.Identifier.GetLocation(), display));

        string? message = null;
        foreach (var argument in attribute.NamedArguments)
            if (argument.Key == "Message" && argument.Value.Value is string text)
                message = text;

        return new DeclaredError(
            $"{HintNames.Sanitize(type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))}.DeclaredError.g.cs",
            type.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() : null,
            containers.ToImmutable().ToEquatableArray(),
            PartialDeclaration(declaration),
            Name(declaration),
            code,
            kind,
            message ?? DefaultMessage(kindName),
            ReadMessageSource(type),
            diagnostics.ToImmutable().ToEquatableArray());
    }

    // "partial record struct Money<T>": the keywords that say what kind of type it is, and its name. Modifiers and
    // constraints stand on the type's own declaration and are not repeated.
    private static string PartialDeclaration(TypeDeclarationSyntax type) {
        var keyword = type switch {
            RecordDeclarationSyntax record => record.ClassOrStructKeyword.IsKind(SyntaxKind.StructKeyword)
                ? "record struct"
                : "record",
            _ => type.Keyword.ValueText
        };
        return $"partial {keyword} {Name(type)}";
    }

    private static string Name(TypeDeclarationSyntax type) {
        var name = type.Identifier.Text;
        if (type.TypeParameterList is not { Parameters.Count: > 0 } parameters)
            return name;

        return $"{name}<{string.Join(", ", parameters.Parameters.Select(static parameter => parameter.Identifier.Text))}>";
    }

    private static MessageSource ReadMessageSource(ITypeSymbol type) {
        for (var current = type; current is not null; current = current.BaseType)
            foreach (var member in current.GetMembers("Message"))
                if (member is IPropertySymbol {
                        IsStatic: false, DeclaredAccessibility: Accessibility.Public,
                        Type.SpecialType: SpecialType.System_String,
                        GetMethod.DeclaredAccessibility: Accessibility.Public
                    } property)
                    return property.NullableAnnotation == NullableAnnotation.Annotated
                        ? MessageSource.NullableProperty
                        : MessageSource.Property;

        return MessageSource.Fixed;
    }

    /// <summary>The message a declared error gets when it names none, per kind; mirrored in the published reference.</summary>
    internal static string DefaultMessage(string kind) {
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

    private static string Emit(DeclaredError error) {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine();
        if (error.Namespace is not null) {
            sb.AppendLine($"namespace {error.Namespace}");
            sb.AppendLine("{");
        }

        var indent = error.Namespace is null ? "" : "    ";
        foreach (var container in error.Containers) {
            sb.AppendLine($"{indent}{container}");
            sb.AppendLine($"{indent}{{");
            indent += "    ";
        }

        // Code and Kind are explicit implementations: a member of the error with one of those names stays its own, and
        // neither is a property a serializer writes.
        var contract = $"{InterfaceName}<{error.Self}>";
        var message = error.MessageSource switch {
            MessageSource.Property => "Message",
            MessageSource.NullableProperty => $"Message ?? {SourceLiterals.String(error.Message)}",
            _ => SourceLiterals.String(error.Message)
        };
        sb.AppendLine($"{indent}{error.Declaration} : {contract}");
        sb.AppendLine($"{indent}{{");
        sb.AppendLine($"{indent}    static string {contract}.Code => {SourceLiterals.String(error.Code)};");
        sb.AppendLine($"{indent}    static {ErrorKindName} {contract}.Kind => {error.Kind};");
        sb.AppendLine($"{indent}    string {contract}.Message => {message};");
        sb.AppendLine($"{indent}}}");

        for (var depth = error.Containers.Length; depth > 0; depth--) {
            indent = indent.Substring(4);
            sb.AppendLine($"{indent}}}");
        }

        if (error.Namespace is not null)
            sb.AppendLine("}");

        return sb.ToString();
    }
}
