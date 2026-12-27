---
type: Specification
title: "Spec 0136: Typst's diagnostics as data"
description: "A failed compilation lists each error with its message, place and hints, and says when a PDF standard refuses the document's content and why, so an application need not match Typst's sentences."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-27T17:00:00Z }
status: stable
---
# Spec 0136: Typst's diagnostics as data

## Intent

The baseline is [PDF documents: errors](../docs/capabilities/pdf-documents.mdx#errors). A compilation can fail although the
template is correct: PDF/A refuses an emoji no font has, or a picture in CMYK, both of which a plain PDF prints. A user can
change that content when told what it is. The exception carries Typst's output as one text, so an application has to
match English sentences to find out, and an upgrade of Typst breaks the match without a word.

After this change the exception says what was refused and why.

## User scenarios

### A user learns which character cannot be archived (P1)

Given a letter with an emoji and the standard PDF/A-2b:

- When it is compiled, then the exception names the reason `MissingGlyph`, the standard and the character.
- When the letter has a CMYK color instead, then the reason is `CmykColor`.
- When it is compiled as a plain PDF, then it succeeds.

### A developer finds the mistake in a template (P2)

- Given a template with several mistakes, when it is compiled, then each is one diagnostic with file, line, column and hints, and
  none is reported as content a standard refuses.
- Given a font family that does not exist, when the document is compiled, then the PDF lists one warning.

## Requirements

- FR-001: A failed compilation MUST list each error and warning Typst reports, in Typst's order, with severity, message, hints and,
  where Typst names one, the file, line and column, both counted from one.
- FR-002: A successful compilation MUST list its warnings in the same form, and an empty list when there are none.
- FR-003: An error with which a PDF standard refuses a document that compiles MUST be marked as such, with the standards Typst names and
  one of these reasons: a character no font has (with the character), a CMYK color, transparency, an embedded PDF, anything
  else. An error of a document that does not compile MUST NOT be marked.
- FR-004: What Typst printed MUST stay available as text. Output without a diagnostic, and a message that looks like one, MUST NOT
  fail the reading or hide the compilation's failure.
- FR-005: Each reason MUST be tested against the bundled Typst, so that an upgrade that changes a wording fails a test.

## Success criteria

- SC-001: An application tells its users of refused content without a word of Typst's output in its code.

## Out of scope

- Texts for users. They are the application's, in its languages.
- The call stack Typst prints. It stays in the text.
- Counting the pages of a PDF and joining PDFs; [ADR-0284](../docs/decisions/0284-typst-diagnostics-are-read-from-its-output.md) says why.

## Decisions

- [ADR-0284](../docs/decisions/0284-typst-diagnostics-are-read-from-its-output.md): why Elarion reads text, which reasons have a
  kind, and why the package neither counts pages nor joins files.
