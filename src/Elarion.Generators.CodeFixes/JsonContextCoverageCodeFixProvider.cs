using System.Collections.Immutable;
using System.Composition;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Editing;
using Microsoft.CodeAnalysis.Formatting;
using Microsoft.CodeAnalysis.Simplification;
using Microsoft.CodeAnalysis.Text;

namespace Elarion.Generators.CodeFixes;

/// <summary>
/// Fixes ELRPC016 (<see cref="JsonContextCoverageAnalyzer"/>): adds <c>[JsonSerializable(typeof(T))]</c> for the
/// missing type to the module's JSON context, or, when the module has none, creates the context in the module's
/// folder and namespace (ADR-0149). A nested type (<c>CreateInvoice.Command</c>) gets a <c>TypeInfoPropertyName</c>
/// made of its containing types' names and its own, because the handlers of a module share the simple names
/// <c>Command</c>, <c>Query</c> and <c>Response</c>, which System.Text.Json would otherwise name its metadata after.
/// </summary>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(JsonContextCoverageCodeFixProvider))]
[Shared]
public sealed class JsonContextCoverageCodeFixProvider : CodeFixProvider {
    private const string SerializableAttribute = "global::System.Text.Json.Serialization.JsonSerializable";

    /// <inheritdoc />
    public override ImmutableArray<string> FixableDiagnosticIds { get; } =
        ImmutableArray.Create(JsonContextCoverageAnalyzer.DiagnosticId);

    /// <inheritdoc />
    public override FixAllProvider GetFixAllProvider() {
        return WellKnownFixAllProviders.BatchFixer;
    }

    /// <inheritdoc />
    public override Task RegisterCodeFixesAsync(CodeFixContext context) {
        foreach (var diagnostic in context.Diagnostics) {
            var properties = diagnostic.Properties;
            if (!properties.TryGetValue(JsonContextCoverageAnalyzer.ContractTypeDisplayProperty, out var display)
                || display is null)
                continue;

            var shortName = properties.TryGetValue(JsonContextCoverageAnalyzer.ContractTypeShortProperty, out var shortDisplay)
                            && shortDisplay is not null
                ? shortDisplay
                : display;
            if (properties.TryGetValue(JsonContextCoverageAnalyzer.ContextProperty, out var contextName)
                && contextName is not null) {
                context.RegisterCodeFix(
                    CodeAction.Create(
                        $"Add [JsonSerializable(typeof({shortName}))] to {SimpleName(contextName)}",
                        ct => AddToContextAsync(context.Document.Project.Solution, context.Document.Project.Id,
                            contextName, properties, ct),
                        nameof(JsonContextCoverageCodeFixProvider) + ".Add"),
                    diagnostic);
                continue;
            }

            if (!properties.TryGetValue(JsonContextCoverageAnalyzer.ModuleNameProperty, out var moduleName)
                || moduleName is null)
                continue;

            var className = ContextClassName(moduleName);
            context.RegisterCodeFix(
                CodeAction.Create(
                    $"Create {className} with [JsonSerializable(typeof({shortName}))]",
                    ct => CreateContextAsync(context.Document, className, properties, ct),
                    nameof(JsonContextCoverageCodeFixProvider) + ".Create"),
                diagnostic);
        }

        return Task.CompletedTask;
    }

    /// <summary>The class name of a created context: the module's name as an identifier, then <c>JsonContext</c>.</summary>
    public static string ContextClassName(string moduleName) {
        var sb = new StringBuilder(moduleName.Length + 11);
        var upper = true;
        foreach (var ch in moduleName) {
            if (!char.IsLetterOrDigit(ch) && ch != '_') {
                upper = true;
                continue;
            }

            sb.Append(upper ? char.ToUpperInvariant(ch) : ch);
            upper = false;
        }

        if (sb.Length == 0 || char.IsDigit(sb[0]))
            sb.Insert(0, '_');
        return sb + "JsonContext";
    }

    private static async Task<Solution> AddToContextAsync(
        Solution solution,
        ProjectId projectId,
        string contextMetadataName,
        ImmutableDictionary<string, string?> properties,
        CancellationToken cancellationToken) {
        var project = solution.GetProject(projectId);
        var compilation = project is null ? null : await project.GetCompilationAsync(cancellationToken).ConfigureAwait(false);
        var contextType = compilation?.GetTypeByMetadataName(contextMetadataName);
        if (contextType is null)
            return solution;

        // The declaration that already lists types, so the new line sits with the others; else the first one.
        ClassDeclarationSyntax? target = null;
        foreach (var reference in contextType.DeclaringSyntaxReferences) {
            if (await reference.GetSyntaxAsync(cancellationToken).ConfigureAwait(false) is not ClassDeclarationSyntax
                declaration)
                continue;

            target ??= declaration;
            if (LastSerializableList(declaration) is not null) {
                target = declaration;
                break;
            }
        }

        if (target is null || solution.GetDocument(target.SyntaxTree) is not { } document)
            return solution;

        var attributeList = CreateAttributeList(properties)
            .WithAdditionalAnnotations(Formatter.Annotation);
        var anchor = LastSerializableList(target);
        ClassDeclarationSyntax updated;
        if (anchor is null) {
            updated = target.WithAttributeLists(target.AttributeLists.Add(attributeList));
        } else {
            var index = target.AttributeLists.IndexOf(anchor);
            updated = target.WithAttributeLists(target.AttributeLists.Insert(index + 1,
                attributeList.WithLeadingTrivia(anchor.GetLeadingTrivia().Where(t =>
                    t.IsKind(SyntaxKind.WhitespaceTrivia)))));
        }

        var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        if (root is null)
            return solution;

        document = document.WithSyntaxRoot(root.ReplaceNode(target, updated));
        document = await CleanUpAsync(document, cancellationToken).ConfigureAwait(false);
        return document.Project.Solution;
    }

    private static async Task<Solution> CreateContextAsync(
        Document handlerDocument,
        string className,
        ImmutableDictionary<string, string?> properties,
        CancellationToken cancellationToken) {
        var project = handlerDocument.Project;
        properties.TryGetValue(JsonContextCoverageAnalyzer.NamespaceProperty, out var ns);

        // The module class's folder, so the context sits beside the module; for a module part, the handler's.
        IEnumerable<string> folders = handlerDocument.Folders;
        if (properties.TryGetValue(JsonContextCoverageAnalyzer.ModuleTypeProperty, out var moduleType)
            && moduleType is not null
            && await project.GetCompilationAsync(cancellationToken).ConfigureAwait(false) is { } compilation
            && compilation.GetTypeByMetadataName(moduleType) is { } module) {
            foreach (var reference in module.DeclaringSyntaxReferences)
                if (project.Solution.GetDocument(reference.SyntaxTree) is { } moduleDocument) {
                    folders = moduleDocument.Folders;
                    break;
                }
        }

        var fileName = className + ".cs";
        foreach (var existing in project.Documents)
            if (existing.Name == fileName && existing.Folders.SequenceEqual(folders)) {
                fileName = className + ".Generated.cs";
                break;
            }

        var fileScoped = project.ParseOptions is CSharpParseOptions { LanguageVersion: >= LanguageVersion.CSharp10 };
        var classDeclaration = SyntaxFactory.ClassDeclaration(className)
            .WithModifiers(SyntaxFactory.TokenList(
                SyntaxFactory.Token(SyntaxKind.InternalKeyword),
                SyntaxFactory.Token(SyntaxKind.SealedKeyword),
                SyntaxFactory.Token(SyntaxKind.PartialKeyword)))
            .WithAttributeLists(SyntaxFactory.SingletonList(CreateAttributeList(properties)))
            .WithBaseList(SyntaxFactory.BaseList(SyntaxFactory.SingletonSeparatedList<BaseTypeSyntax>(
                SyntaxFactory.SimpleBaseType(SyntaxFactory.ParseTypeName(
                        "global::System.Text.Json.Serialization.JsonSerializerContext")
                    .WithAdditionalAnnotations(Simplifier.Annotation, Simplifier.AddImportsAnnotation)))));

        MemberDeclarationSyntax member = fileScoped
            ? classDeclaration
                .WithOpenBraceToken(SyntaxFactory.MissingToken(SyntaxKind.OpenBraceToken))
                .WithCloseBraceToken(SyntaxFactory.MissingToken(SyntaxKind.CloseBraceToken))
                .WithSemicolonToken(SyntaxFactory.Token(SyntaxKind.SemicolonToken))
            : classDeclaration;

        CompilationUnitSyntax unit;
        if (string.IsNullOrEmpty(ns)) {
            unit = SyntaxFactory.CompilationUnit().WithMembers(SyntaxFactory.SingletonList(member));
        } else if (fileScoped) {
            unit = SyntaxFactory.CompilationUnit().WithMembers(SyntaxFactory.SingletonList<MemberDeclarationSyntax>(
                SyntaxFactory.FileScopedNamespaceDeclaration(SyntaxFactory.ParseName(ns!))
                    .WithMembers(SyntaxFactory.SingletonList(member))));
        } else {
            unit = SyntaxFactory.CompilationUnit().WithMembers(SyntaxFactory.SingletonList<MemberDeclarationSyntax>(
                SyntaxFactory.NamespaceDeclaration(SyntaxFactory.ParseName(ns!))
                    .WithMembers(SyntaxFactory.SingletonList(member))));
        }

        var document = project.AddDocument(
            fileName,
            EndWithNewLine(unit.NormalizeWhitespace(eol: "\n")).WithAdditionalAnnotations(Formatter.Annotation),
            folders);
        document = await CleanUpAsync(document, cancellationToken).ConfigureAwait(false);
        return document.Project.Solution;
    }

    // A file ends with a line break, as the repository's own and an IDE's new files do.
    private static CompilationUnitSyntax EndWithNewLine(CompilationUnitSyntax unit) {
        return unit.WithEndOfFileToken(unit.EndOfFileToken.WithLeadingTrivia(SyntaxFactory.EndOfLine("\n")));
    }

    private static AttributeListSyntax CreateAttributeList(ImmutableDictionary<string, string?> properties) {
        properties.TryGetValue(JsonContextCoverageAnalyzer.ContractTypeDisplayProperty, out var display);
        properties.TryGetValue(JsonContextCoverageAnalyzer.TypeInfoPropertyNameProperty, out var propertyName);

        var arguments = new List<AttributeArgumentSyntax> {
            SyntaxFactory.AttributeArgument(SyntaxFactory.TypeOfExpression(
                SyntaxFactory.ParseTypeName(display ?? "object")
                    .WithAdditionalAnnotations(Simplifier.Annotation, Simplifier.AddImportsAnnotation)))
        };
        if (!string.IsNullOrEmpty(propertyName))
            arguments.Add(SyntaxFactory.AttributeArgument(
                SyntaxFactory.NameEquals("TypeInfoPropertyName"),
                null,
                SyntaxFactory.LiteralExpression(
                    SyntaxKind.StringLiteralExpression, SyntaxFactory.Literal(propertyName!))));

        var attribute = SyntaxFactory.Attribute(
            SyntaxFactory.ParseName(SerializableAttribute)
                .WithAdditionalAnnotations(Simplifier.Annotation, Simplifier.AddImportsAnnotation),
            SyntaxFactory.AttributeArgumentList(SyntaxFactory.SeparatedList(arguments)));
        return SyntaxFactory.AttributeList(SyntaxFactory.SingletonSeparatedList(attribute));
    }

    private static AttributeListSyntax? LastSerializableList(ClassDeclarationSyntax declaration) {
        AttributeListSyntax? last = null;
        foreach (var list in declaration.AttributeLists)
            foreach (var attribute in list.Attributes) {
                var name = attribute.Name.ToString();
                if (name.EndsWith("JsonSerializable", StringComparison.Ordinal)
                    || name.EndsWith("JsonSerializableAttribute", StringComparison.Ordinal))
                    last = list;
            }

        return last;
    }

    private static async Task<Document> CleanUpAsync(Document document, CancellationToken cancellationToken) {
        document = await ImportAdder.AddImportsAsync(document, Simplifier.AddImportsAnnotation,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        document = await Simplifier.ReduceAsync(document, Simplifier.Annotation, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return await Formatter.FormatAsync(document, Formatter.Annotation, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    // "A.B.Outer+InvoicingJsonContext" reads "InvoicingJsonContext".
    private static string SimpleName(string metadataName) {
        var cut = Math.Max(metadataName.LastIndexOf('.'), metadataName.LastIndexOf('+'));
        return cut < 0 ? metadataName : metadataName.Substring(cut + 1);
    }
}
