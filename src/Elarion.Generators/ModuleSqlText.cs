using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Elarion.Generators;

/// <summary>
/// The SQL text of a C# expression as the module boundary's checks read it: a string literal, the text parts of an
/// interpolated string, or a <c>+</c> concatenation of them, scanned as one text, with
/// <see cref="SqlRelationScanner.Hole"/> for a value the code computes. Shared by <see cref="ModuleReadDiscovery"/>,
/// which records the names the text reads, and <see cref="IncompleteRelationNameAnalyzer"/>, which reports a name the
/// text completes at run time.
/// </summary>
internal static class ModuleSqlText {
    private const char Hole = SqlRelationScanner.Hole;

    /// <summary>
    /// The SQL text of <paramref name="node"/>, or <see langword="null"/> when it holds none. A literal inside a
    /// concatenation is scanned with the concatenation, not alone.
    /// </summary>
    public static string? TextOf(SyntaxNode node, SemanticModel model, CancellationToken ct) {
        if (node.Parent is BinaryExpressionSyntax { RawKind: (int)SyntaxKind.AddExpression })
            return null;

        switch (node) {
            case LiteralExpressionSyntax { RawKind: (int)SyntaxKind.StringLiteralExpression } literal:
                return literal.Token.ValueText;
            case InterpolatedStringExpressionSyntax interpolated:
                return InterpolatedText(interpolated, model, ct);
            case BinaryExpressionSyntax { RawKind: (int)SyntaxKind.AddExpression } binary:
                var sb = new StringBuilder();
                var any = false;
                AppendConcatenation(binary, sb, ref any, model, ct);
                return any ? sb.ToString() : null;
            default:
                return null;
        }
    }

    /// <summary>What a text holds of a name it completes at run time, with "{…}" for a value the code computes.</summary>
    public static string Fragment(string text, SqlRelationScanner.Incomplete name) {
        return text.Substring(name.Start, name.Length).Replace(Hole.ToString(), "{…}")
            .Replace(SqlRelationScanner.KnownName.ToString(), "{…}");
    }

    private static void AppendConcatenation(ExpressionSyntax expression, StringBuilder sb, ref bool any,
        SemanticModel model, CancellationToken ct) {
        switch (expression) {
            case BinaryExpressionSyntax { RawKind: (int)SyntaxKind.AddExpression } binary:
                AppendConcatenation(binary.Left, sb, ref any, model, ct);
                AppendConcatenation(binary.Right, sb, ref any, model, ct);
                return;
            case ParenthesizedExpressionSyntax parenthesized:
                AppendConcatenation(parenthesized.Expression, sb, ref any, model, ct);
                return;
            case LiteralExpressionSyntax { RawKind: (int)SyntaxKind.StringLiteralExpression } literal:
                sb.Append(literal.Token.ValueText);
                any = true;
                return;
            case InterpolatedStringExpressionSyntax interpolated:
                sb.Append(InterpolatedText(interpolated, model, ct));
                any = true;
                return;
            default:
                // A value the code computes breaks the text: nothing is read across it, and a name it touches is only
                // part of a name ("FROM billing." + table), so the hole keeps the text's own spacing.
                sb.Append(ValueOf(expression, model, ct));
                return;
        }
    }

    private static string InterpolatedText(InterpolatedStringExpressionSyntax interpolated, SemanticModel model,
        CancellationToken ct) {
        var sb = new StringBuilder();
        foreach (var content in interpolated.Contents)
            if (content is InterpolatedStringTextSyntax text)
                sb.Append(text.TextToken.ValueText);
            else if (content is InterpolationSyntax interpolation)
                sb.Append(ValueOf(interpolation.Expression, model, ct));
            else
                sb.Append(Hole);

        return sb.ToString();
    }

    // How a value the code computes is scanned: the table of a [SqlRecord] (Invoice.Table, which the SQL generator
    // writes) is a whole relation the build knows, any other value a hole. The record's table is not read from it here:
    // the record's own declaration reports it.
    private static char ValueOf(ExpressionSyntax expression, SemanticModel model, CancellationToken ct) {
        return expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Table" } access &&
               model.GetSymbolInfo(access.Expression, ct).Symbol is INamedTypeSymbol type &&
               type.GetAttributes().Any(static a =>
                   a.AttributeClass?.ToDisplayString() == ModuleReadDiscovery.SqlRecordAttribute)
            ? SqlRelationScanner.KnownName
            : Hole;
    }
}
