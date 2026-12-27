using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Elarion.Typst;

/// <summary>
/// Reads the diagnostics out of what <c>typst compile</c> prints on standard error. Typst has no machine-readable format:
/// of its two, <c>short</c> drops the hints, so this reads <c>human</c>, the default. Every wording it knows is
/// checked against the bundled Typst by <c>TypstDiagnosticsTests</c>; a wording it does not know leaves the message as it is.
/// </summary>
/// <remarks>
/// <code>
/// error: PDF/A-2b error: the text `"漢"` could not be displayed with font `"Libertinus Serif"`
///   ┌─ @local/acme-documents:1.0.0/letter.typ:2:34
///   │
/// 2 │   text(font: "Libertinus Serif")[#data.text]
///   │                                   ^^^^^^^^^
///   │
///   = hint: try using a different font
/// </code>
/// A diagnostic starts at the beginning or after an empty line. Typst prints a message as it is, so the text of a
/// template's <c>panic</c> can look like any of these lines. The place is therefore the first line of its form that the empty
/// line of the source excerpt follows, and everything before it is the message.
/// </remarks>
internal static partial class TypstDiagnosticParser {
    private const string ErrorPrefix = "error: ";
    private const string WarningPrefix = "warning: ";

    public static IReadOnlyList<TypstDiagnostic> Parse(string output) {
        if (string.IsNullOrWhiteSpace(output)) return [];

        var lines = output.ReplaceLineEndings("\n").Split('\n');
        var diagnostics = new List<TypstDiagnostic>();
        for (var start = 0; start < lines.Length;) {
            if (!Starts(lines, start)) {
                start++;
                continue;
            }

            var end = start + 1;
            while (end < lines.Length && !Starts(lines, end)) end++;
            diagnostics.Add(ParseOne(lines.AsSpan(start, end - start)));
            start = end;
        }

        return diagnostics;
    }

    private static bool Starts(string[] lines, int index) =>
        (index == 0 || lines[index - 1].Length == 0)
        && (lines[index].StartsWith(ErrorPrefix, StringComparison.Ordinal)
            || lines[index].StartsWith(WarningPrefix, StringComparison.Ordinal));

    private static TypstDiagnostic ParseOne(ReadOnlySpan<string> lines) {
        var severity = lines[0].StartsWith(ErrorPrefix, StringComparison.Ordinal)
            ? TypstDiagnosticSeverity.Error
            : TypstDiagnosticSeverity.Warning;
        var location = FindLocation(lines, out var messageEnd);
        if (location is null) messageEnd = FindEndWithoutLocation(lines);

        var prefix = severity == TypstDiagnosticSeverity.Error ? ErrorPrefix : WarningPrefix;
        var message = string.Join('\n', lines[..messageEnd].ToArray())[prefix.Length..].Trim();
        return new TypstDiagnostic {
            Severity = severity,
            Message = message,
            Location = location,
            Hints = ReadHints(lines[messageEnd..]),
            Violation = severity == TypstDiagnosticSeverity.Error ? ReadViolation(message) : null
        };
    }

    private static TypstSourceLocation? FindLocation(ReadOnlySpan<string> lines, out int index) {
        for (index = 1; index < lines.Length - 1; index++) {
            if (LocationPattern().Match(lines[index]) is { Success: true } match
                && lines[index + 1].AsSpan().Trim() is "│"
                && TryNumber(match.Groups["line"], out var line)
                && TryNumber(match.Groups["column"], out var column))
                return new TypstSourceLocation(match.Groups["file"].Value, line, column + 1);
        }

        return null;
    }

    private static int FindEndWithoutLocation(ReadOnlySpan<string> lines) {
        for (var index = 1; index < lines.Length; index++)
            if (HintPattern().IsMatch(lines[index]))
                return index;

        return lines.Length;
    }

    // A hint can span lines, which are indented further than its first one. An empty line ends the list.
    private static List<string> ReadHints(ReadOnlySpan<string> lines) {
        var hints = new List<string>();
        foreach (var line in lines) {
            if (HintPattern().Match(line) is { Success: true } match) hints.Add(match.Groups["text"].Value.TrimEnd());
            else if (hints.Count > 0 && line.Length == 0) break;
            else if (hints.Count > 0) hints[^1] += "\n" + line.Trim();
        }

        return hints;
    }

    private static TypstExportViolation? ReadViolation(string message) {
        if (EmbeddedPdfPattern().IsMatch(message))
            return new TypstExportViolation { Kind = TypstExportViolationKind.EmbeddedPdf };

        if (StandardsPattern().Match(message) is not { Success: true } match) return null;

        var standards = new List<TypstPdfStandard>();
        foreach (var name in match.Groups["standard"].Captures.Select(capture => capture.Value))
            if (TypstPdfStandardExtensions.TryParseDisplayName(name, out var standard))
                standards.Add(standard);

        var reason = message[match.Length..];
        if (MissingGlyphPattern().Match(reason) is { Success: true } glyph)
            return new TypstExportViolation {
                Kind = TypstExportViolationKind.MissingGlyph,
                Standards = standards,
                Text = Unescape(glyph.Groups["text"].Value)
            };

        return new TypstExportViolation {
            Kind = reason.Contains("missing a CMYK profile", StringComparison.Ordinal) ? TypstExportViolationKind.CmykColor
                : TransparencyPattern().IsMatch(reason) ? TypstExportViolationKind.Transparency
                : TypstExportViolationKind.Other,
            Standards = standards
        };
    }

    // Typst quotes a text as a literal of its language: \u{200d} for a character that shows nothing, \" for a quote.
    private static string Unescape(string literal) {
        if (!literal.Contains('\\', StringComparison.Ordinal)) return literal;

        return EscapePattern().Replace(literal, static match => match.Groups["code"] is { Success: true } code
            ? Rune.TryCreate(int.Parse(code.ValueSpan, NumberStyles.HexNumber, CultureInfo.InvariantCulture), out var rune)
                ? rune.ToString()
                : match.Value
            : match.Groups["character"].Value switch {
                "n" => "\n",
                "r" => "\r",
                "t" => "\t",
                var character => character
            });
    }

    private static bool TryNumber(Group group, out int value) =>
        int.TryParse(group.ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out value);

    [GeneratedRegex(@"^\s*┌─ (?<file>.+):(?<line>\d+):(?<column>\d+)$", RegexOptions.CultureInvariant)]
    private static partial Regex LocationPattern();

    [GeneratedRegex(@"^\s+= hint: (?<text>.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex HintPattern();

    [GeneratedRegex(@"^(?:(?<standard>PDF/[A-Z]+-[0-9a-z]+)(?:, )?)+ error: ", RegexOptions.CultureInvariant)]
    private static partial Regex StandardsPattern();

    [GeneratedRegex("""^the text `"(?<text>(?:\\.|[^"\\])*)"` could not be displayed""", RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex MissingGlyphPattern();

    [GeneratedRegex(@"\b(?:contains|has) transparency\b", RegexOptions.CultureInvariant)]
    private static partial Regex TransparencyPattern();

    [GeneratedRegex(@"^(?:embedding PDFs is currently not supported in this export mode|the version of the PDF is too high)$", RegexOptions.CultureInvariant)]
    private static partial Regex EmbeddedPdfPattern();

    [GeneratedRegex(@"\\(?:u\{(?<code>[0-9a-fA-F]{1,6})\}|(?<character>.))", RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex EscapePattern();
}
