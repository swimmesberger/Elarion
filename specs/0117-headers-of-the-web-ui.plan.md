---
type: Plan
title: "Plan 0117: the pages of the web UI are protected in the browser"
description: "Where the content security policy is written and sent, and which test covers each requirement of spec 0117."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-26T21:00:00Z }
status: draft
---
# Plan 0117: the pages of the web UI are protected in the browser

The plan for [spec 0117](0117-headers-of-the-web-ui.md). The policy and the rejected alternatives are in
[ADR-0273](../docs/decisions/0273-the-pages-of-the-web-ui-come-with-a-content-security-policy.md).

## What changes

- `ElarionWebUiOptions.ContentSecurityPolicy`: the directives in the order they are sent, with the default ones in it.
- `WebUiPolicy`: checks the directives and writes the header once, when the web UI is mapped.
- `WebUiEndpoint`: sends it with every HTML file, before the status is decided, so a `304` has it too.

## Tests

All in `WebUiEndToEndTests`, over a real Kestrel host, unless named otherwise.

| Requirement | Tests |
|---|---|
| FR-001, FR-002, FR-006, FR-008 | `EveryPage_CarriesTheContentSecurityPolicy_AndNoOtherAnswerDoes` |
| FR-003 | `TheApplication_ChangesSingleDirectives`, `TheApplication_SendsNoPolicy_OrOneOfItsOwn` |
| FR-004 | `ADirectiveThatWouldBreakThePolicy_IsRefusedWhenTheWebUiIsMapped` |
| FR-005 | `TheApplication_SendsNoPolicy_OrOneOfItsOwn` |
| FR-007 | by hand, in a browser: see below |

For FR-007, a page with the components of the UI packages was built with Vite and served by `MapElarionWebUi` with the
default policy, in a Chromium browser. The table, the form with its client-side validation, combobox, date picker, dialog,
sheet, menu, popover, select and tooltip opened in their places and looked as they should, and a `data:` image was shown.
The browser reported one refusal, the validation library's probe for `eval`, which it does without. A script written into
the page and a script from another origin did not run, and a page of another origin could not frame the application.
