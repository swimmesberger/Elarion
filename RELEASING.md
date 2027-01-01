# Releasing Elarion

Elarion versions are driven by **`<VersionPrefix>` in `Directory.Build.props`**, which is the
single source of truth for the *next* version. You declare the next version there once; every push
to `main` publishes it as a preview, and a single workflow promotes it to a stable release.

## The model

| Stage | `VersionPrefix` | Published | Docs reference |
| --- | --- | --- | --- |
| Working toward the next version | `0.1.1` | — | last release |
| Push to `main` | `0.1.1` | `0.1.1-preview.{run}.{attempt}` (CI, [`publish.yml`](.github/workflows/publish.yml)) | last release |
| Run the **Release** workflow | `0.1.1` | **stable `0.1.1`**, git tag `v0.1.1` | **`0.1.1`** |
| After release (automatic) | `0.1.2` | `0.1.2-preview.*` on next push | `0.1.1` |

The docs always pin the **latest stable release** because the release workflow rewrites the
`Version="…"` literal and `dotnet add package … --version …` argument of every `Elarion*` package reference
in `README.md` and `docs/**` as part of cutting the release. Third-party package references in snippets keep their own versions.
Preview versions are never written into the docs.

> A preview package (`0.1.1-preview.42`) and the stable package (`0.1.1`) are distinct versions in
> NuGet/npm — "releasing the preview" means rebuilding and publishing a stable `0.1.1` from the same
> source, not re-labelling the preview artifact.

## Cutting a release

1. Make sure `main` is green and `<VersionPrefix>` is the version you want to ship (bump it to a
   minor/major by hand if the next release is more than a patch).
2. Move the changes you're shipping under `## [Unreleased]` in [`CHANGELOG.md`](CHANGELOG.md). GitHub takes at most
   125,000 characters as release notes. For a longer section the release shows only the text before its first `###`
   heading and a link to the changelog, so say there what a reader must know.
3. Run the **Release** workflow (Actions → *Release* → *Run workflow*). Leave the version input
   empty to use `VersionPrefix`, or type an explicit `MAJOR.MINOR.PATCH` to override.

The workflow ([`release.yml`](.github/workflows/release.yml)) then:

- syncs the doc version literals to the release version and rolls the changelog
  `[Unreleased]` → `[<version>] - <date>` (via [`scripts/release.mjs`](scripts/release.mjs));
- commits to `main` through the GitHub API (so GitHub signs them and they show as **Verified**) and
  tags `v<version>`;
- bumps `VersionPrefix` to the next patch and commits it (so previews keep climbing);
- creates a GitHub Release, which fires the `release: published` job in `publish.yml` to build, test,
  and push the stable NuGet + npm packages from the tag;
- starts [`deploy-docs.yml`](.github/workflows/deploy-docs.yml) on `main`, so the website shows the new version.

Both release commits carry `[skip ci]`, so they don't trigger a redundant preview publish. They don't deploy the website
either, which is why the workflow starts that itself. When only that job fails, run it again alone (*Re-run failed jobs*).

## One-time setup: release identity

The workflow pushes to the protected `main` branch and creates a release that must trigger
`publish.yml`. The default `GITHUB_TOKEN` can do neither (it can't bypass branch protection, and
events it creates don't start other workflows), so the release runs as a **GitHub App**:

1. Create a GitHub App (org or personal) with repository permission **Contents: write**, and install
   it on this repository.
2. Add the App to the branch's bypass list:
   - **Rulesets** (Settings → Rules → Rulesets → your `main` ruleset → **Bypass list** → *Add
     bypass*): select the App and set its bypass mode to **Always** — the release pushes directly
     to `main`, so *Pull request* mode would not exempt it. The App must already be installed on the
     repo to appear in the picker. If a separate ruleset targets tags (`refs/tags/*`) and restricts
     creation, add the App to that ruleset's bypass list too — the workflow pushes a `v<version>` tag.
   - **Classic protection:** add the App under *Allow specified actors to bypass required pull
     requests* (and the push-restriction allowlist if enabled).
3. Add `RELEASE_APP_ID` as a repository **variable** (the App ID is not sensitive) and
   `RELEASE_APP_PRIVATE_KEY` as a repository **secret** (the generated private key, full PEM
   contents).

A fine-grained PAT with `contents: write` from a user on the bypass list works as a drop-in
alternative — swap the `actions/create-github-app-token` step for the PAT secret in
`release.yml`. A GitHub App is preferred (not tied to a person, scoped, no expiry churn).

## One-time setup: a new npm package

`publish.yml` holds no npm token: it publishes by trusted publishing (OIDC), and npm keeps the trusted
publisher per package. A package npm has never seen has none, so the first push to `main` that adds or
renames an npm package fails at *Publish to npm* with `ENEEDAUTH`; its siblings still publish. NuGet does
not need this step: its trusted publishing policy belongs to the account, so a new `Elarion.*` package
publishes on its first push.

Before merging a change that adds or renames a package under `src/elarion-*`, or right after the failed
run, publish the package once by hand and let it trust the workflow. Use the account that owns the
`@swimmesberger` scope (`npm login`), from a clean checkout:

1. Build it the way `publish.yml` does: `npm ci` at the repository root (the packages are one npm workspace),
   `npm run build` in every package it links (`matrix.linked`), then `npm run build` and `npm test` in the
   package itself.
2. Give it the version and tag the run would have used. On a push that is
   `npm version <VersionPrefix>-preview.<run>.<attempt> --no-git-tag-version --no-workspaces-update`, published with
   `--tag preview`. Pin each `@swimmesberger/*` peer to `^<version>`, as the *Pin Elarion peers* step does.
   Publish the peer before the package that needs it.
3. `npm publish --access public --tag preview`, then
   `npm trust github <name> --repo swimmesberger/Elarion --file publish.yml --allow-publish --yes`.
4. Restore `package.json` (and the root `package-lock.json`, if npm touched it). Every later push publishes the package by OIDC.

A rename leaves the old package on npm: point its users to the new name with
`npm deprecate <old-name> "Renamed to <new-name>"`.

## Manual scripts

The release steps are plain Node scripts you can run locally to preview the edits:

```bash
node scripts/release.mjs prepare 0.1.1     # set VersionPrefix, sync docs, roll changelog
node scripts/release.mjs notes 0.1.1       # print the changelog notes for a version
node scripts/release.mjs bump-prefix 0.1.2 # set VersionPrefix for the next dev cycle
```
