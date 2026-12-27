---
type: Architecture Decision Record
title: "ADR-0284: Typst's diagnostics are read from its output"
description: "Elarion.Typst parses the text the Typst CLI prints into diagnostics and names the reasons a PDF standard refuses content, pinned by tests against the bundled version; counting pages and joining PDFs stay out of the package."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-27T17:00:00Z }
status: stable
---
# ADR-0284: Typst's diagnostics are read from its output

- Status: Accepted
- Date: 2026-12-27
- Related: [ADR-0093](0093-typst-pdf-rendering.md) (the package drives the pinned Typst CLI),
  [ADR-0094](0094-in-process-typst-engine.md) (an engine inside the process), [spec 0136](../../specs/0136-typst-diagnostics.md)

## Context

An application that archives as PDF/A has to tell its user which character or picture is refused. The exception held Typst's
output as one text, so the application matched its sentences with regular expressions.

Typst 0.15.1 prints diagnostics in two formats, `human` and `short`, both meant for people. There is no JSON. `short` drops the hints.

The same application counts the pages of finished PDFs with a parser of its own and joins them by running them through
Typst, at several times their size in memory. Whether this package should do both was asked together with the diagnostics.

## Decision

1. **The package reads the `human` format**, the default, into `TypstDiagnostic`: severity, message, place, hints. Elarion pins the
   Typst version, so it is the one place where text and version belong together. The shape is the one an engine inside the process would
   report, so ADR-0094's later option keeps it.
2. **`Violation` marks what the export refuses**, recognised by the standard in front of the message. Content a user can
   change has a kind of its own: a missing glyph, CMYK, transparency, an embedded PDF. Everything else is `Other`.
3. **Each kind is provoked in a test with the bundled Typst.** An upgrade that words one differently fails the build. At run time an
   unknown wording ends as `Other` or without a violation, never as a wrong kind.
4. **`Output` keeps the text**, and the log gets it.
5. **No page count and no joining.** Neither renders anything or needs Typst, and both would give every user of the package a PDF
   library. The published page names one and its limits.

## Consequences

- `Diagnostics` and `Warnings` change their type; the changelog says what to write.
- A template's `panic` prints what it likes. Text with an empty line and `error:` after it reads as a second diagnostic. The compilation has
  failed anyway, and the text comes from the application's own template or data.
- An application with its own Typst executable of another version may lose a kind.

## What was found about page count and joining

Measured on 2026-12-27 with files of Typst 0.15.1:

- **Licences.** PDFsharp was MIT in 6.2.4 and is AGPL-3.0-only from 6.5.1. iText is AGPL. PdfPig 0.1.16 is Apache-2.0, has no
  dependency on .NET 9 and later, and is marked as compatible with AOT.
- **PdfPig does both** in a line each: `PdfDocument.Open(stream).NumberOfPages` and `PdfMerger.Merge(streams, output)`.
- **The joined file loses its conformance.** Its catalog holds the pages only: no output intent, metadata, language, structure, names or outline.
  A method of this package next to `PdfStandards` would suggest otherwise.
- **Memory follows the number of objects, not the size.** Joining 1,000 letters (25 MB) peaked at 406 MB, 4,000 letters (99 MB) at 1.2 GB, and
  150 files of pictures (290 MB) at 167 MB.

## Rejected alternatives

- **`--diagnostic-format short`.** One line per diagnostic is easier to read, but the hints are missing.
- **Only the text, and a helper that finds the refusal.** The rest of the output would still be parsed by whoever needs it.
- **A method that turns a violation into an `AppError`.** Text and code are the application's.
- **A page count from Typst itself** (`typst query`, or a value the template reports). It runs the compilation a second time or asks something of every
  template, and helps with no PDF from elsewhere.
- **A package `Elarion.Pdf` around PdfPig.** It would wrap two calls and add nothing. If joining has to keep PDF/A, that is a feature to
  specify by itself.
