namespace Elarion.Typst;

/// <summary>Whether a <see cref="TypstDiagnostic"/> stopped the document.</summary>
public enum TypstDiagnosticSeverity {
    /// <summary>Typst refused the document.</summary>
    Error,

    /// <summary>Typst wrote the document and reports something in it, such as a font family it does not know.</summary>
    Warning
}

/// <summary>
/// One error or warning of Typst: what it says, where in the source, and, when the document compiles but the chosen PDF
/// standard refuses it, why.
/// </summary>
/// <remarks>
/// <see cref="Message"/> and <see cref="Hints"/> are Typst's English sentences for the author of a template. They name files
/// of the server and can quote the document's data, so log them and do not show them to the user. What an application
/// tells its user follows from <see cref="Violation"/>.
/// </remarks>
public sealed record TypstDiagnostic {
    /// <summary>Whether this stopped the document.</summary>
    public required TypstDiagnosticSeverity Severity { get; init; }

    /// <summary>What Typst says, without the severity in front. It can span lines: a template's <c>panic</c> says what it likes.</summary>
    public required string Message { get; init; }

    /// <summary>Where in the source it is, or <see langword="null"/> when Typst names no place.</summary>
    public TypstSourceLocation? Location { get; init; }

    /// <summary>What Typst suggests, in its order.</summary>
    public IReadOnlyList<string> Hints { get; init; } = [];

    /// <summary>
    /// Why the export to PDF refused a document that compiles, or <see langword="null"/> for every other diagnostic, such as a
    /// mistake in the template.
    /// </summary>
    public TypstExportViolation? Violation { get; init; }
}

/// <summary>A place in a Typst source file.</summary>
/// <param name="File">
/// The file as Typst names it: <c>main.typ</c> for the file generated from the request, or a package's file such as
/// <c>@local/acme-documents:1.0.0/invoice.typ</c>.
/// </param>
/// <param name="Line">The line, counted from one.</param>
/// <param name="Column">The column in characters, counted from one as an editor does (Typst's own output counts from zero).</param>
public sealed record TypstSourceLocation(string File, int Line, int Column);

/// <summary>
/// Why the export refuses a document that compiles. The strict standards, PDF/A above all, refuse what a plain PDF
/// prints, so this is often content a user can change and not a mistake in the template.
/// </summary>
public sealed record TypstExportViolation {
    /// <summary>What the export refuses.</summary>
    public required TypstExportViolationKind Kind { get; init; }

    /// <summary>
    /// The requested standards that refuse it, in Typst's order. Empty where Typst names none, as for
    /// <see cref="TypstExportViolationKind.EmbeddedPdf"/>.
    /// </summary>
    public IReadOnlyList<TypstPdfStandard> Standards { get; init; } = [];

    /// <summary>
    /// The text no font can draw, for <see cref="TypstExportViolationKind.MissingGlyph"/>; otherwise <see langword="null"/>. Typst
    /// reports one diagnostic per character, and a sign made of several, such as a keycap emoji, as its parts, some of which
    /// show nothing by themselves.
    /// </summary>
    public string? Text { get; init; }
}

/// <summary>What the export refuses. A kind of its own means that the document's content causes it.</summary>
public enum TypstExportViolationKind {
    /// <summary>Anything else, such as a missing document title. <see cref="TypstDiagnostic.Message"/> says what.</summary>
    Other,

    /// <summary>
    /// A character no available font can draw; <see cref="TypstExportViolation.Text"/> holds it. A plain PDF prints a box or
    /// nothing in its place.
    /// </summary>
    MissingGlyph,

    /// <summary>A CMYK color, for example in a picture.</summary>
    CmykColor,

    /// <summary>A picture or a color with transparency, which PDF/A-1 does not know.</summary>
    Transparency,

    /// <summary>A PDF placed in the document as a picture, which the requested standard or PDF version cannot take.</summary>
    EmbeddedPdf
}
