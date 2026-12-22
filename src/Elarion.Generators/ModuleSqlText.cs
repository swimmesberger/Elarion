using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Elarion.Generators;

/// <summary>
/// The SQL text of a C# expression as the module boundary's checks read it: a string literal, the text parts of an
/// interpolated string, or a <c>+</c> concatenation of them, scanned as one text, with
/// <see cref="SqlRelationScanner.Hole"/> for a value the code computes and <see cref="SqlRelationScanner.KnownName"/>
/// for the table of a <c>[SqlRecord]</c>. Shared by <see cref="ModuleReadDiscovery"/>, which records the names the text
/// reads, and <see cref="IncompleteRelationNameAnalyzer"/>, which reports a name the text completes at run time.
/// </summary>
internal static class ModuleSqlText {
    private const char Hole = SqlRelationScanner.Hole;

    /// <summary>
    /// One text: what is scanned, and the relation each <see cref="SqlRelationScanner.KnownName"/> in it stands for, by
    /// its place in the text.
    /// </summary>
    public sealed record Text(string Value, Dictionary<int, SqlRelationScanner.KnownRelation> Known);

    /// <summary>
    /// The SQL text of <paramref name="node"/>, or <see langword="null"/> when it holds none. A literal inside a
    /// concatenation, also one inside parentheses there, is scanned with the concatenation, not alone, so each text is
    /// read once.
    /// </summary>
    /// <param name="node">The expression.</param>
    /// <param name="model">The semantic model of its tree.</param>
    /// <param name="isOwnRecord">
    /// Whether a <c>[SqlRecord]</c> whose table cannot be read here belongs to the module of the text: its
    /// <c>{Record.Table}</c> is then a whole name of the module's own, otherwise a name the code completes.
    /// </param>
    /// <param name="ct">The cancellation token.</param>
    public static Text? TextOf(SyntaxNode node, SemanticModel model, Func<INamedTypeSymbol, bool> isOwnRecord,
        CancellationToken ct) {
        if (IsPartOfConcatenation(node))
            return null;

        var sb = new StringBuilder();
        var known = new Dictionary<int, SqlRelationScanner.KnownRelation>();
        switch (node) {
            case LiteralExpressionSyntax { RawKind: (int)SyntaxKind.StringLiteralExpression } literal:
                return new Text(literal.Token.ValueText, known);
            case InterpolatedStringExpressionSyntax interpolated:
                AppendInterpolated(interpolated, sb, known, model, isOwnRecord, ct);
                return new Text(sb.ToString(), known);
            case BinaryExpressionSyntax { RawKind: (int)SyntaxKind.AddExpression } binary:
                var any = false;
                AppendConcatenation(binary, sb, known, ref any, model, isOwnRecord, ct);
                return any ? new Text(sb.ToString(), known) : null;
            default:
                return null;
        }
    }

    /// <summary>What a text holds of a name it completes at run time, with "{…}" for a value the code computes.</summary>
    public static string Fragment(string text, SqlRelationScanner.Incomplete name) {
        return text.Substring(name.Start, name.Length).Replace(Hole.ToString(), "{…}")
            .Replace(SqlRelationScanner.KnownName.ToString(), "{…}");
    }

    // Whether the node is an operand of a concatenation, directly or inside parentheses, which is scanned whole.
    private static bool IsPartOfConcatenation(SyntaxNode node) {
        var parent = node.Parent;
        while (parent is ParenthesizedExpressionSyntax)
            parent = parent.Parent;

        return parent is BinaryExpressionSyntax { RawKind: (int)SyntaxKind.AddExpression };
    }

    private static void AppendConcatenation(ExpressionSyntax expression, StringBuilder sb,
        Dictionary<int, SqlRelationScanner.KnownRelation> known, ref bool any, SemanticModel model,
        Func<INamedTypeSymbol, bool> isOwnRecord, CancellationToken ct) {
        switch (expression) {
            case BinaryExpressionSyntax { RawKind: (int)SyntaxKind.AddExpression } binary:
                AppendConcatenation(binary.Left, sb, known, ref any, model, isOwnRecord, ct);
                AppendConcatenation(binary.Right, sb, known, ref any, model, isOwnRecord, ct);
                return;
            case ParenthesizedExpressionSyntax parenthesized:
                AppendConcatenation(parenthesized.Expression, sb, known, ref any, model, isOwnRecord, ct);
                return;
            case LiteralExpressionSyntax { RawKind: (int)SyntaxKind.StringLiteralExpression } literal:
                sb.Append(literal.Token.ValueText);
                any = true;
                return;
            case InterpolatedStringExpressionSyntax interpolated:
                AppendInterpolated(interpolated, sb, known, model, isOwnRecord, ct);
                any = true;
                return;
            default:
                // A value the code computes breaks the text: nothing is read across it, and a name it touches is only
                // part of a name ("FROM billing." + table), so the hole keeps the text's own spacing.
                AppendValue(expression, sb, known, model, isOwnRecord, ct);
                return;
        }
    }

    private static void AppendInterpolated(InterpolatedStringExpressionSyntax interpolated, StringBuilder sb,
        Dictionary<int, SqlRelationScanner.KnownRelation> known, SemanticModel model,
        Func<INamedTypeSymbol, bool> isOwnRecord, CancellationToken ct) {
        foreach (var content in interpolated.Contents)
            if (content is InterpolatedStringTextSyntax text)
                sb.Append(text.TextToken.ValueText);
            else if (content is InterpolationSyntax interpolation)
                AppendValue(interpolation.Expression, sb, known, model, isOwnRecord, ct);
            else
                sb.Append(Hole);
    }

    // How a value the code computes is scanned. The table of a [SqlRecord] (Invoice.Table, which the SQL generator
    // writes) is the relation the record declares, checked as if it were written out where the value stands; the build
    // knows it, so the text's module owns the use as it owns any other. A record whose table cannot be read here is a whole
    // name only when it is the module's own; another module's is a name the code completes. Any other value is a hole.
    private static void AppendValue(ExpressionSyntax expression, StringBuilder sb,
        Dictionary<int, SqlRelationScanner.KnownRelation> known, SemanticModel model,
        Func<INamedTypeSymbol, bool> isOwnRecord, CancellationToken ct) {
        if (expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Table" } access &&
            model.GetSymbolInfo(access.Expression, ct).Symbol is INamedTypeSymbol type &&
            type.GetAttributes().FirstOrDefault(static a =>
                a.AttributeClass?.ToDisplayString() == ModuleReadDiscovery.SqlRecordAttribute) is { } record) {
            if (ModuleReadDiscovery.RecordTable(record) is { } relation) {
                known[sb.Length] = relation;
                sb.Append(SqlRelationScanner.KnownName);
                return;
            }

            if (isOwnRecord(type)) {
                sb.Append(SqlRelationScanner.KnownName);
                return;
            }
        }

        sb.Append(Hole);
    }
}
