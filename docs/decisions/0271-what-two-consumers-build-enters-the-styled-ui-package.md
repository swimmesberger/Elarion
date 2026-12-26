---
type: Architecture Decision Record
title: "ADR-0271: What two consumers build enters the styled UI package"
description: "A generic component enters @swimmesberger/elarion-ui when two consumers of the package need it, beside the ones a bound component uses or a contract asks for; and the theme gains the tones success and warning, which shadcn/ui does not name."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-26T18:00:00Z }
status: stable
---
# ADR-0271: What two consumers build enters the styled UI package

- Status: Accepted
- Date: 2026-12-26
- Amends: [ADR-0112](0112-elarion-ships-ui-components.md) (sections 3 and 7)

## Context

[ADR-0112](0112-elarion-ships-ui-components.md), section 7, lets a component into `@swimmesberger/elarion-ui` when a
bound component uses it or when it binds a framework contract. Everything else stays with the application. The rule
keeps the package small, and it also keeps out parts that are neither bound nor particular to an application: a list of
labelled facts, a progress bar. Several applications on Elarion wrote those again, and so did the pages of
`Elarion.Jobs`, the first packaged module with a user interface. A packaged module is the harder case: it cannot take
the application's version, so without a shared one its pages look different from the pages around them.

Section 3 makes shadcn/ui's token names the package's names. shadcn/ui names one tone, `--destructive`. Applications
that show that something went well or needs attention each added a token, nearly all of them as `--success` and
`--warning`. A component of the package could not read those, because nothing promises that they exist.

## Decision

### 1. A second consumer is enough

A component enters the styled package when one of these holds:

1. a bound component uses it;
2. it binds a framework contract;
3. **two consumers of the package need it**, and it knows nothing of an application's domain. An application is a
   consumer, and so is a packaged module Elarion ships.

What stays out is unchanged: a component of an application's domain, a brand, a shell layout. A component that needs a
new runtime dependency (a rich-text editor, a chart, a data grid with its own state) stays out under the third reason
however many need it; it needs a contract, and a decision of its own.

A need is shown by code that exists, not expected. The pull request says which consumers wrote the component before, and
a packaged module of this repository that wrote it uses the shared one in the same change.

### 2. The theme names `--success` and `--warning`

`theme.css` defines both in light and dark and maps them to Tailwind's colours. Each is one colour: text and icons on
the page, on a card and on a tint of itself keep a contrast of at least 4.5 to 1 with the default values. There is no
`-foreground` pair, because no component fills an area with a tone. An application that has tokens of these names keeps
its values; one that has other names maps them in its stylesheet.

## Consequences

- An application removes its copies of generic parts, and a packaged module looks like the application around it.
- The package grows faster. The two consumers are the brake: a component one application wants stays there.
- Elarion maintains the accessibility of more parts. That is the point: they were each done once per application.
- A theme made for shadcn/ui alone shows success and warning in the package's default colours until it sets them.

## Rejected alternatives

- **Keep the rule and let bound components use the new parts.** A data table that uses a progress bar only so that the
  bar may ship would bend the component to the rule.
- **A second package for generic parts.** Two packages with the same tokens, peers and versions, and a line between them
  that nobody can predict.
- **Copy the parts into each packaged module.** This is what `Elarion.Jobs` did. A fix then reaches one module.
- **A token per use (`--success-surface`, `--success-border`).** Tints of one colour give the same look, and an
  application sets two values instead of six.
- **A blue tone for information.** A neutral message says it as well, and most themes have no such colour.
