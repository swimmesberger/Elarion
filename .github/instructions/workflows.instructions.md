---
description: 'Rules for GitHub Actions workflows and for publishing'
applyTo: '.github/workflows/**'
---

# GitHub Actions workflows and publishing

The rules for `.github/workflows/`. This file is their source; `AGENTS.md` points here.

## Action versions

Whenever adding or editing a workflow, look up the latest release of **every** `uses:`
action first and pin it. Do not rely on remembered versions: stale action pins cause runner deprecation
warnings and avoidable breakage.
Look a release up with `gh api repos/<owner>/<action>/releases/latest --jq .tag_name`.

## Keep CI fast

Every pull request waits for CI, and it already does too much rather than too little. Do not add a job, a step or a
sample's tests to it, and do not propose one as a follow-up, unless the maintainer asked for it. A change that affects a
sample runs that sample's tests by hand before the review instead.

## Publishing

Trusted publishing uses OIDC. `<VersionPrefix>` in `Directory.Build.props` is the source of truth for the
next version; see [`RELEASING.md`](../../RELEASING.md). Pushes to `main` publish
`{VersionPrefix}-preview.{run}.{attempt}`. The Release workflow promotes the current version to stable,
synchronizes doc version literals, rolls the changelog, tags `v<version>`, bumps the next patch, and creates
the GitHub Release that triggers stable publishing. It uses a GitHub App intentionally to bypass protection
and trigger the downstream workflow; keep other workflow changes tokenless unless a registry requires
credentials.

npm keeps the trusted publisher per package, so a new or renamed npm package cannot publish by OIDC until it
has been published once by hand: adding one to the `publish-npm` matrix needs the step in
[`RELEASING.md`](../../RELEASING.md#one-time-setup-a-new-npm-package), not an npm token.

## What runs when

- A change of texts alone (`docs/`, `specs/`, `website/`, the Markdown files at the root, the agents' instructions) starts
  only the repository checks. The list of paths stands in `ci.yml`, `publish.yml` and `firmware.yml`: change it in all
  three. A text that a test or a package reads stays in it (`docs/reference/packages.mdx`, `.agents/skills/elarion/`).
- The tests of `Elarion.Tests` run once per commit: in `ci.yml` for a pull request, in `publish.yml` for a push to `main`
  and a release, where they come before the first package is pushed. Keep them there.
- `firmware.yml` runs for a pull request that changes what it builds or talks to directly, and for every push to `main`.

## The repository checks

`check.yml` runs `make check` (the tools' tests and `tools/check_repo.py`) on every push and pull request;
`commits.yml` checks the title and the commits of a pull request with `tools/check_commits.py`. Both need only
Python's standard library. Keep them apart from `ci.yml`, which builds and tests the framework.
