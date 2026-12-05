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
