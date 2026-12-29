---
type: Architecture Decision Record
title: "ADR-0307: No promise before 1.0, and one way in for a battery"
description: "Until 1.0 any package may change in any release, and an application adapts from the changelog. There are no stability levels, no recorded API and no compatibility check; what is promised is decided for 1.0. A new battery needs a second real application."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-28T18:30:00Z }
status: stable
---
# ADR-0307: No promise before 1.0, and one way in for a battery

- Status: Accepted
- Date: 2026-12-28
- Related: [ADR-0305](0305-a-package-is-a-battery-and-keeps-its-internals.md) (what a battery and a package are),
  [ADR-0271](0271-what-two-consumers-build-enters-the-styled-ui-package.md) (two consumers admit a UI component),
  [Framework review](../framework-review-2026-12.md), which proposed a stability level per package

## Context

The framework review proposed a stability level for each package and a frozen core. The question behind it is when Elarion
promises something about its shape.

Several applications are built on Elarion while it is designed, and their needs are what the design is measured against. It
changes fast because of that: between 0.5.2 and 2026-12-28, 23 days, `Elarion.Abstractions`, `Elarion`, `Elarion.AspNetCore` and
`Elarion.Validation` had 141 binary breaks. The maintainer expects the design to settle within a few months, and coding agents
adapt the applications until then.

They adapt from the changelog, and it carries that. Of the 69 types that went in these 23 days, extension classes aside, 60 are
named in its `Unreleased` section. The nine others belong to the in-memory scheduler and the JSON-RPC endpoint, which were
removed as a whole.

Elarion comes with its batteries, as Rails and Laravel do. That breadth is intended. What has no rule yet is how a new one gets
in.

## Decision

1. **Until 1.0 no package promises anything about its shape.** Any package may change or go in any release, `Elarion` as well as
   the youngest battery. A better design wins over compatibility, always.

2. **So nothing is built to hold a promise.** No stability levels, no recorded public API, no comparison that blocks a change, no
   deprecated members, no packages that forward to others.

3. **An application adapts from what a change leaves behind**, which `AGENTS.md` asks for already: the entry in `CHANGELOG.md` that
   names what went and what to write instead, and the published page that shows the new form. An entry is written for a reader
   who has only the old code and the compiler's error: it uses the old name.

4. **An application moves all its Elarion packages together,** to one version. A mix is not supported. A module that ships in a package
   of its own and was compiled against an earlier version may have to be compiled again.

5. **What is promised is decided for 1.0,** with what is known then. 1.0 is the release that makes promises, not the one that has
   enough features.

6. **A new battery is admitted when a second real application needs it.** Its ADR says:
   - the two needs, described and never named;
   - the closest existing blocks, and what each cannot do (`AGENTS.md`, "One building block per behavior");
   - the package that ADR-0305 gives it.

   A store or a provider of an existing battery is no new battery and needs no second application. The maintainer can admit a
   battery for one application; the ADR then says why in a sentence.

   The rule lives in `AGENTS.md` under the architecture boundaries, where every session reads it, and the `adr` and `spec` skills
   ask its questions. `check_repo.py` holds the part a program can see: each package has a row on
   [the package page](../reference/packages.mdx) (spec 0154, FR-012). The judgement is the maintainer's, by accepting the ADR.

## Consequences

- The design stays free, and each application pays with its updates. That is a good trade while the same people see both sides,
  and a bad one once strangers build on Elarion. That is when point 5 is due.
- `CHANGELOG.md` says that minor releases may break. It has to say any release.
- The changelog is an interface: what it leaves out, an agent has to find in the history. A comparison of a release with the one
  before (`Microsoft.DotNet.ApiCompat.Tool`) takes seconds per package and finds what was forgotten. It is worth running
  before a release, and stops nothing.
- For 1.0, three findings are kept here. `Elarion.Abstractions`, `Elarion`, `Elarion.Sql`, `Elarion.Sql.PostgreSql`,
  `Elarion.AspNetCore` and `Elarion.Validation` depend on nothing outside themselves after ADR-0305, so a core could be
  promised without the batteries. The 16 application assemblies in this repository, generated code included, use 237 of its
  689 top-level public types, so it should be trimmed first. `Microsoft.CodeAnalysis.PublicApiAnalyzers` can record it and leave
  out namespaces, and does not see that a new interface member is a break; ApiCompat does.

## Rejected alternatives

- **Two levels now, stable and preview, with a frozen core.** This was the first draft. The core changes as fast as the
  batteries, for the same good reason. A promise would either slow the design down or be broken.
- **The levels as a label without a promise.** A user would read a promise into them.
- **Recording the public API now, to see it change.** Every change of the core would edit a text file, and parallel branches would
  conflict there, to inform a review that reads the same change in the code.
- **An admission rule for 1.0 only.** A battery that nobody needs costs its upkeep from the first day, promise or not.
