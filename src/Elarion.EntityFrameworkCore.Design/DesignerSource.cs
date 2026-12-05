using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Elarion.EntityFrameworkCore.Design;

/// <summary>
/// The text of a migration's Designer file (<c>&lt;id&gt;.Designer.cs</c>).
/// </summary>
internal static class DesignerSource {
    /// <summary>
    /// Removes every statement of <c>BuildTargetModel</c> that declares an entity
    /// (<c>modelBuilder.Entity(…, b =&gt; …)</c> and <c>modelBuilder.SharedTypeEntity(…, b =&gt; …)</c>) and leaves
    /// everything else as it was: the attributes, the class, and the statements about the model as a whole
    /// (annotations such as <c>ProductVersion</c>, sequences).
    /// </summary>
    /// <returns>The new text, or <see langword="null"/> when the file declares no entity.</returns>
    public static string? RemoveEntities(string source) {
        var root = CSharpSyntaxTree.ParseText(source).GetRoot();
        var method = root.DescendantNodes().OfType<MethodDeclarationSyntax>().FirstOrDefault(m =>
            m.Identifier.ValueText == "BuildTargetModel"
            && m.ParameterList.Parameters.Count == 1
            && m.Body is not null);
        if (method?.Body is not { } body)
            return null;

        var builder = method.ParameterList.Parameters[0].Identifier.ValueText;
        var text = root.SyntaxTree.GetText();
        var removed = new HashSet<int>();
        foreach (var statement in body.Statements) {
            if (!DeclaresEntity(statement, builder))
                continue;
            var span = text.Lines.GetLinePositionSpan(statement.Span);
            for (var line = span.Start.Line; line <= span.End.Line; line++)
                removed.Add(line);
        }

        if (removed.Count == 0)
            return null;

        // Rebuilt line by line from the original text, so the byte order mark's absence, the line endings and
        // every kept line stay exactly as EF Core wrote them. Inside the method, the blank lines that separated
        // the removed statements collapse into one.
        var bodyLines = text.Lines.GetLinePositionSpan(body.Span);
        var result = new System.Text.StringBuilder(source.Length);
        var lastKeptWasBlank = false;
        for (var index = 0; index < text.Lines.Count; index++) {
            if (removed.Contains(index))
                continue;
            var line = text.Lines[index];
            var inBody = index > bodyLines.Start.Line && index < bodyLines.End.Line;
            var blank = string.IsNullOrWhiteSpace(text.ToString(line.Span));
            if (inBody && blank && (lastKeptWasBlank || NextKeptLineClosesBody(index)))
                continue;
            result.Append(text.ToString(line.SpanIncludingLineBreak));
            lastKeptWasBlank = blank;
        }

        return result.ToString();

        bool NextKeptLineClosesBody(int blankLine) {
            for (var next = blankLine + 1; next < text.Lines.Count; next++) {
                if (removed.Contains(next))
                    continue;
                var content = text.ToString(text.Lines[next].Span).Trim();
                if (content.Length == 0)
                    continue;
                // A directive in front of the closing brace (#pragma warning restore) is trivia of that brace.
                return next == bodyLines.End.Line
                    || (content.StartsWith('#') && FirstCodeLineAfter(next) == bodyLines.End.Line);
            }

            return false;
        }

        int FirstCodeLineAfter(int directiveLine) {
            for (var next = directiveLine + 1; next < text.Lines.Count; next++) {
                var content = text.ToString(text.Lines[next].Span).Trim();
                if (content.Length != 0 && !content.StartsWith('#'))
                    return next;
            }

            return -1;
        }
    }

    /// <summary>
    /// Replaces <c>BuildTargetModel</c> by a <c>TargetModel</c> that is the model of the model snapshot, which is
    /// the newest migration's model by definition. The property refuses to answer once a later migration of the
    /// same context exists in the assembly: from then on the snapshot is that migration's model, and a wrong
    /// model must not be handed to the SQL generator silently.
    /// </summary>
    /// <param name="designer">The Designer file as <c>dotnet ef migrations add</c> wrote it.</param>
    /// <param name="migrationId">The migration's id.</param>
    /// <param name="snapshotType">The snapshot class, fully qualified (<see cref="TypeName"/>).</param>
    /// <returns>The new text, or <see langword="null"/> when the file has no <c>BuildTargetModel</c> or names no context.</returns>
    public static string? ReuseSnapshot(string designer, string migrationId, string snapshotType) {
        var root = CSharpSyntaxTree.ParseText(designer).GetRoot();
        var method = root.DescendantNodes().OfType<MethodDeclarationSyntax>().FirstOrDefault(m =>
            m.Identifier.ValueText == "BuildTargetModel" && m.Body is not null);
        if (method?.Parent is not ClassDeclarationSyntax type)
            return null;

        var context = type.AttributeLists.SelectMany(list => list.Attributes)
            .FirstOrDefault(attribute => attribute.Name.ToString() is "DbContext" or "DbContextAttribute")
            ?.ArgumentList?.Arguments.FirstOrDefault()?.Expression.ToString();
        if (context is null)
            return null;

        var text = root.SyntaxTree.GetText();
        var documentation = method.GetLeadingTrivia().FirstOrDefault(trivia => trivia.HasStructure);
        var firstLine = text.Lines.GetLineFromPosition(
            documentation.HasStructure ? documentation.SpanStart : method.SpanStart).LineNumber;
        var lastLine = text.Lines.GetLineFromPosition(method.Span.End).LineNumber;
        var methodLine = text.ToString(text.Lines.GetLineFromPosition(method.SpanStart).Span);
        var indent = methodLine[..(methodLine.Length - methodLine.TrimStart().Length)];
        var newLine = designer.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var literalId = SymbolDisplay.FormatLiteral(migrationId, quote: true);

        string[] property = [
            "/// <inheritdoc />",
            "public override global::Microsoft.EntityFrameworkCore.Metadata.IModel TargetModel",
            "{",
            "    get",
            "    {",
            "        // Written by Elarion.EntityFrameworkCore.Design: the newest migration's model is the model",
            "        // snapshot's. The next 'dotnet ef migrations add' rewrites this file; until it has, a later",
            "        // migration must not find the snapshot's model here.",
            $"        foreach (var type in typeof({type.Identifier.ValueText}).Assembly.GetTypes())",
            "        {",
            "            var migration = (global::Microsoft.EntityFrameworkCore.Migrations.MigrationAttribute)global::System.Attribute.GetCustomAttribute(",
            "                type, typeof(global::Microsoft.EntityFrameworkCore.Migrations.MigrationAttribute));",
            "            var context = (global::Microsoft.EntityFrameworkCore.Infrastructure.DbContextAttribute)global::System.Attribute.GetCustomAttribute(",
            "                type, typeof(global::Microsoft.EntityFrameworkCore.Infrastructure.DbContextAttribute));",
            $"            if (migration != null && context != null && context.ContextType == {context}",
            $"                && global::System.StringComparer.OrdinalIgnoreCase.Compare(migration.Id, {literalId}) > 0)",
            "            {",
            "                throw new global::System.InvalidOperationException(",
            $"                    \"The Designer file of migration \" + {literalId} + \" takes its model from the model snapshot, which is right for the newest migration only, but \" + migration.Id + \" is newer. Add the newer migration again with 'dotnet ef migrations add' (delete its two files and restore the snapshot it was generated from first), so that Elarion.EntityFrameworkCore.Design rewrites this file.\");",
            "            }",
            "        }",
            "",
            $"        return _targetModel ??= new {snapshotType}().Model;",
            "    }",
            "}",
            "",
            "private global::Microsoft.EntityFrameworkCore.Metadata.IModel _targetModel;",
        ];

        var result = new System.Text.StringBuilder(designer.Length);
        for (var index = 0; index < text.Lines.Count; index++) {
            if (index < firstLine || index > lastLine) {
                result.Append(text.ToString(text.Lines[index].SpanIncludingLineBreak));
                continue;
            }

            if (index != firstLine)
                continue;
            foreach (var line in property)
                result.Append(line.Length == 0 ? "" : indent + line).Append(newLine);
        }

        return result.ToString();
    }

    /// <summary>
    /// The fully qualified name (<c>global::Namespace.Class</c>) of the first class a source file declares.
    /// </summary>
    public static string? TypeName(string source) {
        var type = CSharpSyntaxTree.ParseText(source).GetRoot()
            .DescendantNodes().OfType<ClassDeclarationSyntax>().FirstOrDefault();
        if (type is null)
            return null;

        var namespaces = type.Ancestors().OfType<BaseNamespaceDeclarationSyntax>()
            .Select(declaration => declaration.Name.ToString()).Reverse();
        return "global::" + string.Join(".", [.. namespaces, type.Identifier.ValueText]);
    }

    private static bool DeclaresEntity(StatementSyntax statement, string builder)
        => statement is ExpressionStatementSyntax {
            Expression: InvocationExpressionSyntax {
                Expression: MemberAccessExpressionSyntax {
                    Expression: IdentifierNameSyntax receiver,
                    Name: var name,
                },
                ArgumentList.Arguments: { Count: > 0 } arguments,
            },
        }
        && receiver.Identifier.ValueText == builder
        && name.Identifier.ValueText is "Entity" or "SharedTypeEntity"
        && arguments[^1].Expression is LambdaExpressionSyntax;
}
