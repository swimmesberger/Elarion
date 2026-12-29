# Contributing to Elarion

Thanks for your interest in improving Elarion. This document covers how to build, validate, and
extend the framework, the architectural boundaries that keep it reusable, and how releases are
published.

By participating in this project you agree to abide by the [Code of Conduct](CODE_OF_CONDUCT.md).

## Getting started

```bash
git clone https://github.com/swimmesberger/Elarion.git
cd Elarion
dotnet restore Elarion.slnx
dotnet build Elarion.slnx --configuration Release
```

You need the **.NET 11 SDK** (see [`global.json`](global.json) for the exact version) and, for the npm packages,
**Node.js 20.11+** (the `engines` floor in their `package.json`). The packages target `net11.0` only
([ADR-0136](docs/decisions/0136-runtime-packages-target-the-current-dotnet-release-only.md)), so no other runtime
is needed and the build CI packs is the build its tests ran.

Three failures come from the machine rather than the change:

- *A compatible .NET SDK was not found* — another `dotnet` install is first on `PATH`. List the installs with
  `which -a dotnet` (each has its own `--list-sdks`), then point `DOTNET_ROOT` and `PATH` at the one that has the
  SDK `global.json` pins.
- `OperationSchemaGenerationToolTests` running for minutes and then failing with *MSB4216: Could not run the
  "CheckForImplicitPackageReferenceOverrides" task because MSBuild could not create or connect to a task host* — the
  same cause, when only `DOTNET_ROOT` points at the right install. These tests build a fixture application with the
  `dotnet` that comes first on `PATH`, so the rest of the suite passes while they fail. Put the install that has the
  pinned SDK first on `PATH` as well, and run that class again.
- A website build that fails with *Can't resolve '@vercel/turbopack-next/internal/font/google/font'* — an earlier
  build ran without network access (a sandbox, a dropped connection), could not download the Google fonts, and
  left that failure in the build cache. Delete `website/.next` and build again with network access.

## Validation

Run the same checks CI runs before opening a pull request:

```bash
# .NET
dotnet build Elarion.slnx --configuration Release
dotnet test --project tests/Elarion.Tests/Elarion.Tests.csproj --configuration Release
dotnet pack Elarion.slnx --configuration Release --no-build

# npm packages and the samples' web apps — at the repository root
npm ci
npm run build
npm test
npm pack --dry-run --workspace src/elarion-ui   # each package under src/elarion-* you changed
```

`Elarion.Jobs`, `Elarion.Auditing.PostgreSql`, `Elarion.Settings`, `Elarion.Workflows`, `Elarion.Devices` and `Elarion.Devices.Updates` carry their
module's UI package (`web/` in the project's folder) in their NuGet package. A build without it works, but `dotnet pack` refuses a package whose UI package was not built: run the
npm block first, then build and pack.

The npm packages under `src/elarion-*`, the UI packages under `src/Elarion.*/web` and the samples' web apps and UI packages are one npm workspace
([ADR-0199](docs/decisions/0199-the-repository-s-npm-packages-and-samples-share-one-npm-workspace.md)): the root
`package.json` lists them, and there is one `package-lock.json`, at the root. Install there, never in a member's
folder, so that each dependency they share (React, the router, TanStack Query, Zod and their types) resolves to one
copy; two copies of a type make TypeScript reject a value of one where the other is expected. `npm run build` builds
the members in the order the root `package.json` lists them, a package after the packages it links. To work on
one package, address it from the root: `npm test --workspace src/elarion-ui`. A new sample web app or UI package
that links a package with `file:` joins the `workspaces` list; `make check` fails until it does, and when the
lockfile resolves a shared dependency to two copies.

When changing the TypeScript generator, also generate from a representative `rpc-schema.json` and
type-check the emitted `rpc-types.ts`, `rpc-schemas.ts`, and `rpc-client.ts` under
`moduleResolution: NodeNext`.

`TreatWarningsAsErrors` is enabled, so a warning fails the build. Keep the tree warning-clean.

### Repository layout

The repository's own layout is checked separately from the framework: that every `AGENTS.md` has its
`CLAUDE.md` router, every pattern rule its mirror, every page under `docs/` its frontmatter and its index or
`meta.json` entry, every ADR a status that agrees with its frontmatter, and every spec its sections, and that the npm workspace
keeps one copy of each shared dependency.

```bash
make check            # the tools' tests and tools/check_repo.py; offline, a second
make check-commits    # the commits of this branch against the remote's default branch
```

Both need **Python 3.10+** and nothing else: the tools use the standard library only, and nothing in the
package build depends on them. Without `make`, run the commands of the `Makefile` directly
(`python3 -m unittest discover -s tools/tests`, `python3 tools/check_repo.py`,
`python3 tools/check_commits.py`). CI runs them in `check.yml` and `commits.yml`.

[`AGENTS.md`](AGENTS.md) describes the layout; [`docs/guide.md`](docs/guide.md) says what lives where under
`docs/`, and [`docs/workflow.md`](docs/workflow.md) how a change gets from idea to merge.

## Architecture boundaries

Elarion is a reusable framework. Keep it independent from any downstream application — do not
mention, depend on, or optimize for a consuming app by name. Application-specific domain code,
database conventions, UI frameworks, and deployment quirks belong in consuming repositories.

- Core framework packages stay reusable and domain-neutral.
- `Elarion.Abstractions` must not depend on runtime integration packages.
- `Elarion` may depend on abstractions but should avoid ASP.NET Core, EF Core, and transport
  concerns.
- `Elarion.Schema` owns the schema export (`rpc-schema.json`), and `Elarion.JsonRpc` the JSON-RPC format MCP speaks
  (`JsonRpcDispatcher`, its telemetry), both without ASP.NET Core dependencies.
- `Elarion.AspNetCore` owns the operation wire, the HTTP transport, and ASP.NET Core-specific behavior.
- The way to data is the SQL session (`Elarion.Sql`). The EF Core packages are an adapter with a closed list of features;
  an extension needs a decision record ([ADR-0303](docs/decisions/0303-ef-core-is-an-adapter-with-a-closed-list-of-features.md)).
- Source generators emit deterministic, inspectable code and fail with diagnostics for unsupported
  patterns. Do not add runtime reflection scanning where compile-time generation is feasible.

See [`docs/reference/packages.mdx`](docs/reference/packages.mdx) for the full package map.

## Source generators

- Add or update Roslyn generator tests in [`tests/Elarion.Tests/Generators`](tests/Elarion.Tests/Generators)
  for any source-generation change.
- Record new analyzer diagnostics in `AnalyzerReleases.Unshipped.md` and move them to
  `AnalyzerReleases.Shipped.md` on release. Diagnostic IDs are a stable contract.
- Prefer a clear build-time diagnostic over a silent runtime failure.

## TypeScript client generator

The npm package lives in [`src/elarion-client-generator`](src/elarion-client-generator).

- Keep generated output deterministic.
- Keep the direct API ergonomic (`rpc.clients.get(params, options)`) and the generic transport
  primitive available for advanced adapters.
- Keep one HTTP request per call at the operation's own URL; the client has no batch.
- Use generated Zod schemas for runtime validation by default, with opt-outs/transform hooks.
- Generated code must type-check under modern browser projects and NodeNext projects.
- Do **not** import React, TanStack, Vite, or any downstream framework from generated runtime code.

## Adding public framework surface

Before adding new public API:

- Keep application-specific generators, handlers, modules, and infrastructure out of the Elarion
  packages.
- Add or update Roslyn generator tests for source-generation behavior.
- Add or update schema generation tests when changing the schema exporter, build targets, or
  host-launching code.
- Extend the generated client deliberately when repeated frontend adapter patterns emerge.
- Update the relevant page under [`docs/`](docs/) — documentation is part of the change, not a
  follow-up.

## Commit and PR guidelines

- Commit messages and pull request titles follow [Conventional Commits](https://www.conventionalcommits.org/en/v1.0.0/)
  (e.g. `feat(jsonrpc): …`, `fix(scheduler): …`, `docs: …`): imperative, lowercase, no trailing period, the
  header within 100 characters. The rules are in the "Commits and pull requests" section of
  [`AGENTS.md`](AGENTS.md); CI checks the title and every commit of a pull request.
- Check each commit as you make it by enabling the hook once per clone:
  `git config core.hooksPath tools/hooks`. If the clone already uses a hook manager (husky, lefthook,
  pre-commit), call `python3 tools/check_commits.py --file "$1"` from its commit-msg hook instead, because
  `core.hooksPath` would replace it.
- The checkout holds one symbolic link (`.claude/skills` to `.agents/skills`). On Windows, clone with
  `git config core.symlinks true` and symlink rights (Developer Mode), or replace the link by a copy of the
  folder; the layout check accepts an identical copy.
- Keep pull requests focused; describe the motivation and the user-visible effect.
- Ensure CI is green and documentation is updated before requesting review.

## Publishing

Publishing uses GitHub Actions trusted publishing / OIDC, so no long-lived registry tokens are
stored in the repository. The `publish.yml` workflow runs for pushes to `main`, published GitHub
releases, and manual dispatches.

### Versioning

- Pushes to `main` publish **preview** packages using `VersionPrefix` from
  [`Directory.Build.props`](Directory.Build.props) plus the workflow run identity, e.g.
  `0.2.0-preview.123.1`. Keep `VersionPrefix` set to the next intended release line.
- Release tags may be prefixed with `v` (e.g. `v0.1.0` publishes `0.1.0`).
- Manual dispatches can publish any explicit SemVer version; an empty version input uses the
  automatic preview version.
- Prerelease labels such as `v0.2.0-preview.1`, `v0.2.0-beta.1`, and `v0.2.0-rc.1` are supported.
  NuGet receives them as prerelease packages. npm publishes stable versions with the `latest`
  dist-tag and prerelease versions tagged with the first prerelease label (e.g. `preview`).

### NuGet trusted publishing

| Field | Value |
| --- | --- |
| Repository Owner | `swimmesberger` |
| Repository | `Elarion` |
| Workflow File | `publish.yml` |
| Environment | Leave empty unless the workflow is updated to use a GitHub environment. |

Requires the `NUGET_USER` repository variable (or secret) — the NuGet.org profile name used by
`NuGet/login` for trusted publishing.

### npm trusted publishing

The npm trusted publisher for each npm package (`@swimmesberger/elarion-client-generator`,
`@swimmesberger/elarion-contributions`, `@swimmesberger/elarion-webpush`, `@swimmesberger/elarion-pwa`):

| Field | Value |
| --- | --- |
| Provider | GitHub Actions |
| Repository Owner | `swimmesberger` |
| Repository | `Elarion` |
| Workflow File | `publish.yml` |
| Environment | Leave empty unless the workflow is updated to use a GitHub environment. |

Keep workflow changes tokenless unless a registry explicitly requires otherwise.
