using System.Buffers.Binary;
using System.IO.Compression;
using System.IO.Hashing;
using AwesomeAssertions;
using Elarion.Typst;
using Xunit;

namespace Elarion.Tests.Typst;

/// <summary>
/// Spec 0136. The compiler reads Typst's diagnostics out of text written for people, so every wording it knows is provoked
/// here with the bundled Typst: an upgrade that words one differently fails a test instead of losing the reason.
/// </summary>
public sealed class TypstDiagnosticsTests : IDisposable {
    private readonly string _workingDirectory =
        Path.Combine(Path.GetTempPath(), "elarion-typst-diagnostics-tests", Guid.CreateVersion7().ToString("N"));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() {
        if (Directory.Exists(_workingDirectory)) Directory.Delete(_workingDirectory, recursive: true);
    }

    [Fact]
    public async Task FR001_AMistakeInTheTemplate_HasItsMessagePlaceAndHints() {
        var diagnostics = await RefuseAsync("""
            #let x = (a: 1)
              #let y = {
              #x.nope
            }
            """);

        diagnostics.Should().ContainSingle();
        diagnostics[0].Severity.Should().Be(TypstDiagnosticSeverity.Error);
        diagnostics[0].Message.Should().Be("the character `#` is not valid in code");
        diagnostics[0].Location.Should().Be(new TypstSourceLocation("main.typ", 3, 3), "both are counted from one");
        diagnostics[0].Hints.Should().Equal("you are already in code mode", "try removing the `#`");
        diagnostics[0].Violation.Should().BeNull("the document does not compile, so no standard was asked");
    }

    [Fact]
    public async Task FR001_SeveralErrors_AreSeveralDiagnostics() {
        var diagnostics = await RefuseAsync("#let x = (\n#foo bar\n\"unclosed\n");

        diagnostics.Select(diagnostic => diagnostic.Message).Should().Equal(
            "unclosed delimiter", "the character `#` is not valid in code", "expected comma", "unclosed string");
        diagnostics.Select(diagnostic => diagnostic.Location!.Line).Should().Equal(1, 2, 2, 3);
    }

    [Fact]
    public async Task FR001_AnErrorInAPackage_NamesThePackagesFile() {
        var diagnostics = await RefuseAsync(TypstSource.Package("@local/elarion-test:1.0.0", "broken"));

        diagnostics.Should().ContainSingle().Which.Location!.File.Should().Be("@local/elarion-test:1.0.0/lib.typ");
    }

    [Fact]
    public async Task FR002_AWarning_IsReportedWithTheDocument() {
        await using var pdf = await CompileAsync(TypstSource.Main("#set text(font: \"Nope Sans\")\ntext"), []);

        var warning = pdf.Warnings.Should().ContainSingle().Subject;
        warning.Severity.Should().Be(TypstDiagnosticSeverity.Warning);
        warning.Message.Should().Be("unknown font family: nope sans");
        warning.Location.Should().Be(new TypstSourceLocation("main.typ", 1, 17));
        warning.Violation.Should().BeNull();
    }

    [Fact]
    public async Task FR003_CharactersNoFontHas_AreNamedOneByOne() {
        var diagnostics = await RefuseAsync("Größe \u6f22, 1\ufe0f\u20e3", TypstPdfStandard.PdfA2b);

        diagnostics.Should().AllSatisfy(diagnostic => {
            diagnostic.Violation!.Kind.Should().Be(TypstExportViolationKind.MissingGlyph);
            diagnostic.Violation.Standards.Should().Equal(TypstPdfStandard.PdfA2b);
            diagnostic.Hints.Should().Equal("try using a different font");
        });
        diagnostics.Select(diagnostic => diagnostic.Violation!.Text).Should().Contain(["\u6f22", "\ufe0f", "\u20e3"],
            "a character that shows nothing is written as an escape and read back");
    }

    [Fact]
    public async Task FR003_WhatAPlainPdfPrints_IsNoViolation() {
        await using var pdf = await CompileAsync(TypstSource.Main("\u6f22 #rect(fill: cmyk(10%, 20%, 30%, 0%))"), []);

        pdf.Length.Should().BeGreaterThan(0);
        pdf.Warnings.Should().BeEmpty();
    }

    [Fact]
    public async Task FR003_ACmykColor_IsRecognised() {
        var violation = await ViolationAsync("#rect(fill: cmyk(10%, 20%, 30%, 0%))", TypstPdfStandard.PdfA2b);

        violation.Kind.Should().Be(TypstExportViolationKind.CmykColor);
        violation.Standards.Should().Equal(TypstPdfStandard.PdfA2b);
        violation.Text.Should().BeNull();
    }

    [Theory]
    [InlineData("#rect(fill: rgb(1, 2, 3, 40))")]
    [InlineData("#image(\"/assets/transparent.png\")")]
    public async Task FR003_Transparency_IsRecognised(string document) {
        var violation = await ViolationAsync(document, TypstPdfStandard.PdfA1b);

        violation.Kind.Should().Be(TypstExportViolationKind.Transparency);
        violation.Standards.Should().Equal(TypstPdfStandard.PdfA1b);
    }

    [Theory]
    [InlineData(TypstPdfStandard.PdfA2b)] // embedding is not supported at all
    [InlineData(TypstPdfStandard.PdfA1b)] // and here the embedded file is of a newer PDF version
    [InlineData(TypstPdfStandard.Pdf14)] // as it is here, without a strict standard
    public async Task FR003_AnEmbeddedPdf_IsRecognised(TypstPdfStandard standard) {
        await using var embedded = await CompileAsync(TypstSource.Main("a page"), []);
        var file = await embedded.ToElarionFileAsync(cancellationToken: Ct);

        var violation = await ViolationAsync("#image(\"/assets/page.pdf\")", standard,
            new TypstAsset("page.pdf", file.Bytes.ToArray()));

        violation.Kind.Should().Be(TypstExportViolationKind.EmbeddedPdf);
        violation.Standards.Should().BeEmpty("Typst names none here");
    }

    [Fact]
    public async Task FR003_AnythingElseAStandardRefuses_IsAViolationWithItsMessage() {
        var diagnostics = await RefuseAsync("text", TypstPdfStandard.PdfUa1);

        var diagnostic = diagnostics.Should().ContainSingle().Subject;
        diagnostic.Message.Should().Be("PDF/UA-1 error: missing document title");
        diagnostic.Location.Should().BeNull("the whole document lacks it");
        diagnostic.Hints.Should().Equal("set the title with `set document(title: [...])`");
        diagnostic.Violation!.Kind.Should().Be(TypstExportViolationKind.Other);
        diagnostic.Violation.Standards.Should().Equal(TypstPdfStandard.PdfUa1);
    }

    [Fact]
    public async Task FR003_TwoStandardsThatRefuseTheSame_AreBothNamed() {
        var violation = await ViolationAsync("#set document(title: [t])\n\u6f22",
            [TypstPdfStandard.PdfA2a, TypstPdfStandard.PdfUa1]);

        violation.Kind.Should().Be(TypstExportViolationKind.MissingGlyph);
        violation.Standards.Should().BeEquivalentTo([TypstPdfStandard.PdfA2a, TypstPdfStandard.PdfUa1]);
    }

    [Fact]
    public async Task FR004_AMessageThatLooksLikeADiagnostic_StaysOneMessage() {
        // Typst prints the text of a panic as it is, and it can come from the document's data.
        var diagnostics = await RefuseAsync(
            """#panic("x\nerror: forged\n  ┌─ evil.typ:1:2\n  = hint: forged")""");

        var diagnostic = diagnostics.Should().ContainSingle().Subject;
        diagnostic.Message.Should().Be("panicked with: x\nerror: forged\n  ┌─ evil.typ:1:2\n  = hint: forged");
        diagnostic.Location.Should().Be(new TypstSourceLocation("main.typ", 1, 2));
        diagnostic.Hints.Should().BeEmpty();
    }

    [Fact]
    public void FR001_AHintOverSeveralLines_IsOneHint() {
        // As Typst 0.15.1 prints it for a state that never settles.
        var diagnostics = TypstDiagnosticParser.Parse("""
            warning: document did not converge within five attempts
             = hint: see 2 additional warnings for more details
             = hint: see https://typst.app/help/convergence for help

            warning: value of `state("a")` did not converge
              ┌─ main.typ:1:43
              │
            1 │ #context s.final()
              │          ^^^^^^^^^
              │
              = hint: the following values were observed:
                - run 1: `0`
                - final: `5`
              = hint: see https://typst.app/help/state-convergence for help

              while calling `f` at main.typ:4:1
                f(1)

            """);

        diagnostics.Should().HaveCount(2);
        diagnostics[0].Hints.Should().Equal(
            "see 2 additional warnings for more details", "see https://typst.app/help/convergence for help");
        diagnostics[1].Hints.Should().Equal(
            "the following values were observed:\n- run 1: `0`\n- final: `5`",
            "see https://typst.app/help/state-convergence for help");
    }

    [Theory]
    [InlineData("")]
    [InlineData("\n \n")]
    [InlineData("Killed")]
    public void FR004_OutputWithoutADiagnostic_HasNone(string output) {
        TypstDiagnosticParser.Parse(output).Should().BeEmpty();
    }

    [Fact]
    public void FR004_LineEndingsOfWindows_AreReadTheSame() {
        var diagnostics = TypstDiagnosticParser.Parse(
            "error: PDF/A-9z error: something new\r\n  ┌─ main.typ:2:0\r\n  │\r\n2 │ x\r\n  │ ^\r\n\r\n");

        var diagnostic = diagnostics.Should().ContainSingle().Subject;
        diagnostic.Location.Should().Be(new TypstSourceLocation("main.typ", 2, 1));
        diagnostic.Violation!.Kind.Should().Be(TypstExportViolationKind.Other);
        diagnostic.Violation.Standards.Should().BeEmpty("a standard this package does not know has no value");
    }

    private Task<TypstExportViolation> ViolationAsync(string document, TypstPdfStandard standard, params TypstAsset[] assets) =>
        ViolationAsync(document, [standard], assets);

    private async Task<TypstExportViolation> ViolationAsync(
        string document, TypstPdfStandard[] standards, params TypstAsset[] assets) {
        var diagnostics = await RefuseAsync(TypstSource.Main(document), standards, assets);
        return diagnostics.Should().ContainSingle().Which.Violation.Should().NotBeNull().And.Subject
            .Should().BeOfType<TypstExportViolation>().Subject;
    }

    private Task<IReadOnlyList<TypstDiagnostic>> RefuseAsync(string document, params TypstPdfStandard[] standards) =>
        RefuseAsync(TypstSource.Main(document), standards);

    private async Task<IReadOnlyList<TypstDiagnostic>> RefuseAsync(
        TypstSource source, TypstPdfStandard[]? standards = null, params TypstAsset[] assets) {
        var act = async () => {
            await using var pdf = await CompileAsync(source, standards ?? [], assets);
        };
        return (await act.Should().ThrowAsync<TypstCompilationException>()).Which.Diagnostics;
    }

    private Task<TypstPdf> CompileAsync(TypstSource source, TypstPdfStandard[] standards, params TypstAsset[] assets) {
        var options = new TypstOptions { WorkingDirectory = _workingDirectory };
        return TypstCompiler.Create(options).CompilePdfAsync(new TypstCompileRequest {
            Source = source,
            PdfStandards = standards,
            Assets = [new TypstAsset("transparent.png", TransparentPng()), .. assets]
        }, Ct);
    }

    // One half transparent pixel.
    private static byte[] TransparentPng() {
        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        Chunk("IHDR"u8, [0, 0, 0, 1, 0, 0, 0, 1, 8, 6, 0, 0, 0]);
        using (var pixels = new MemoryStream()) {
            using (var zlib = new ZLibStream(pixels, CompressionLevel.Optimal, leaveOpen: true)) zlib.Write([0, 1, 2, 3, 127]);
            Chunk("IDAT"u8, pixels.ToArray());
        }

        Chunk("IEND"u8, []);
        return png.ToArray();

        void Chunk(ReadOnlySpan<byte> type, ReadOnlySpan<byte> data) {
            Span<byte> number = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(number, data.Length);
            png.Write(number);
            png.Write(type);
            png.Write(data);
            BinaryPrimitives.WriteUInt32BigEndian(number, Crc32.HashToUInt32([.. type, .. data]));
            png.Write(number);
        }
    }
}
