---
type: Architecture Decision Record
title: "ADR-0242: An agent skill ships in the Elarion package"
description: "The elarion skill is packed into the Elarion NuGet package at skills/elarion/, from its one source in .agents/skills, so an application's coding agent gets the skill of the version the application references; no other package ships it."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-20T11:00:00Z }
status: stable
sources:
  - https://devblogs.microsoft.com/dotnet/delivering-skills-in-nuget-packages/
  - https://github.com/NuGet/Client.Tools/tree/main/dotnet-package-skills
---
# ADR-0242: An agent skill ships in the Elarion package

- Status: Accepted
- Date: 2026-12-20
- Related: [ADR-0097](0097-adopt-the-agentic-repository-layout.md) (where the repository keeps its skills)

## Context

The `elarion` skill teaches a coding agent to build on the framework. Until now it was only in this repository, and no
published page told an application how to get it. Elarion is newer than most models' training data and its API changes
between versions, so an agent without the skill writes outdated code, and one with the skill of another version does too.

Microsoft described a convention for skills in NuGet packages in November 2026: a package holds `skills/<name>/SKILL.md`,
and restoring it puts the skill into the NuGet packages folder. Agents do not read that folder. The tool
`dotnet-package-skills` (a prerelease) copies the skills of the packages a project references directly into the
repository. When two packages offer a skill of the same name, it installs neither and reports an error.

## Decision

1. **The `Elarion` package carries the skill** at `skills/elarion/`. Every version of the package has the skill that
   describes it.
2. **Only the `Elarion` package carries it.** Applications are told to reference `Elarion` directly, which is what the
   tool reads, and a second copy would be a name collision.
3. **One source.** The package is packed from `.agents/skills/elarion`, the folder this repository's own agents use.
4. **The skill is written for a reader without this repository.** Samples, pages and ADRs are linked by URL. It sends
   the agent to the docs at the tag of the referenced version first, and the installed package's XML docs decide where
   a page disagrees.
5. **Elarion does not install the skill.** The application runs the tool, or copies the folder. The published page
   says that the tool is a prerelease.

## Consequences

- An application upgrades the skill with the package, by running the tool again.
- The package grows by the size of the skill, about 65 KB before compression. Nothing is added to an application's
  build or output.
- A change of the skill reaches applications with the next release, so it belongs in the change of the behavior it
  describes.
- An application that references `Elarion` only through another package does not get the skill from the tool.
- If the convention changes while it is young, the cost is one pack item and one section of the installation page.

## Rejected alternatives

- **A skill per package** (`Elarion.Sql`, `Elarion.AspNetCore`, …). The skill explains how the packages work together,
  and the parts would have to be split and kept consistent. It stays possible, under names of their own.
- **The skill in every package.** The tool refuses the name when two packages offer it.
- **Copying the skill into the repository during the build**, from the package's MSBuild file. A build that writes
  instructions for an agent into the source tree without being asked is a surprise, and a trust problem.
- **A package of its own**, `Elarion.Skills`. Its version could differ from the framework's, and every application would
  have to know about it.
- **A skill marketplace or a Git reference only.** Both deliver the newest skill, not the one of the referenced version.
- **Waiting for the tool to be stable.** The folder in the package is useful without the tool.
