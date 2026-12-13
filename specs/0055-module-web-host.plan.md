---
type: Plan
title: "Plan 0055: a packaged module's HTTP in its reference host, and its host requirements listed"
description: "How spec 0055 is built: Elarion.Testing.AspNetCore with ElarionWebTestFixture over ASP.NET's TestServer, clients that set the caller on the request's HttpContext; ElarionHostRequirements in Elarion core, which the start check and the composition document read; the module template's reference host on a WebApplicationBuilder, an HTTP install test and a requirements test that writes a README block."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-13T14:00:00Z }
status: stable
---
# Plan 0055: a packaged module's HTTP in its reference host, and its host requirements listed

How [spec 0055](0055-module-web-host.md) is built. No ADR: the package and the API are additions on the seams of
ADR-0154 and ADR-0152, revisable before 1.0; the choices and what was rejected are recorded below.

## State

Implemented 2026-12-13, not yet merged. Checked by hand as the CI job runs it: the packages packed into a local feed
(with a NuGet cache of its own), a module created with `--ui`, its nine tests passed against PostgreSQL in a container,
the two HTTP tests among them. Making `AddItem` `[Auditable]` rewrote the README block with `IAuditTrail` and failed the
requirements test once, the next run passed, and the install tests refused to start with the same requirement; a README
without the markers failed the test and was left as it was (SC-002).

## Modules that change

### `src/Elarion.Testing.AspNetCore` (new; FR-001 to FR-006)

- References `Elarion.Testing.Sql`, `Elarion.AspNetCore` and `Microsoft.AspNetCore.TestHost` (a new central version,
  11.0.0, beside `Microsoft.AspNetCore.Mvc.Testing`), and the shared framework `Microsoft.AspNetCore.App`. Not
  AOT-marked: test-only, like `Elarion.Testing.PostgreSql`.
- `ElarionWebTestFixture : ElarionTestFixture`:
  - `protected abstract WebApplicationBuilder CreateBuilder(ElarionTestDatabase database)`.
  - `StartHostAsync` (sealed override): `CreateBuilder`, then `builder.WebHost.UseTestServer()` unless the builder has
    the test server already (the fixture's, so no subclass forgets it), `Build()`, `ConfigurePipeline(app)`,
    `StartAsync`; returns `app.Services`. A builder the subclass also builds without the fixture adds the test server
    itself: `CreateEmptyBuilder` registers no server, and Development's validation refuses a web host without one.
  - `protected virtual void ConfigurePipeline(WebApplication app)`: `app.UseElarion(); app.MapElarion();`. A
    `WebApplication` adds `UseAuthentication`/`UseAuthorization` itself when the host registered them.
  - `public HttpClient CreateClient(ClaimsPrincipal? user = null)`: `new HttpClient(server.CreateHandler(context =>
    context.User = user ?? anonymous)) { BaseAddress = server.BaseAddress }`. `TestServer.CreateHandler(Action<HttpContext>)`
    sets the caller on the request before the pipeline runs: no header, no scheme, nothing another client could send
    (FR-004). `UseAuthentication` replaces `context.User` only when the host's default scheme succeeds, so the caller
    survives a host with authentication of its own. `CurrentUserMiddleware` (`UseElarion`) copies it into the current
    user as for any request.
  - `CreateClient` marks the fixture committed (FR-005): `ElarionTestFixture` gains an `internal void MarkCommitted()`
    and `InternalsVisibleTo("Elarion.Testing.AspNetCore")`, so the base's public surface does not grow.
  - `StopHostAsync` (sealed override): `StopAsync` and `DisposeAsync` of the `WebApplication` (the `TestServer` with it).
  - `Server` is not exposed: `CreateClient` is the one way in. Revisable if a test needs `TestServer.SendAsync`.
- `Elarion.slnx`, `Directory.Packages.props`, `publish.yml`'s package list if it is explicit, `docs/reference/packages.mdx`.

### `src/Elarion/Hosting` (FR-009, FR-010, FR-013)

- `ElarionHostRequirement` (public sealed record): `Module`, `Kind` (`RequiredPort` or `Capability`),
  `Capability` (`ElarionCapability?`), `Service` (`Type`), `Handlers` (`IReadOnlyList<string>`, empty for a port),
  `Remedy` (`string?`), `Implementations` (`IReadOnlyList<string>`, what the registrations give it), `IsProvided`, and
  `Describe()`, the line the README block shows.
- `ElarionHostRequirements.Of(IServiceCollection services, string module)` and an overload for every composed module.
  Reads the `ElarionPort` and `ElarionCapabilityUse` instances the generated composition registers, and
  `ElarionComposition.ProviderOf`. `FeatureFlags` and `Transactions` are capabilities whose provider the module or the
  database supplies: `FeatureFlags` is listed only when not provided (a flag the module declares is always provided);
  `Transactions` is left out (the database requirement, which the spec leaves out of scope, covers it).
- `ElarionStartCheck.CompositionGaps` is rewritten over `ElarionHostRequirements.Of(services)` for the port and
  capability gaps (FR-010); the sentences stay byte for byte, which the existing start-check tests pin.
- `ElarionCompositionDocument.WriteModule` adds `"capabilities"` after `"extensionPoints"` from the same list (FR-013).
  Additive, so the format stays `1`; the hosting page's excerpt and the composition-document tests follow.

### `src/Elarion.Templates/content/elarion-module` (FR-007, FR-008, FR-011, FR-012)

- `ReferenceHost`: `ElarionWebTestFixture`; `Compose` returns a `WebApplicationBuilder` from
  `WebApplication.CreateEmptyBuilder(new WebApplicationOptions { EnvironmentName = Development })` plus
  `UseTestServer()` (the schema and missing-port tests build it without the fixture) and `AddRouting()`,
  which reads no `appsettings.json` and no environment variable, as `CreateEmptyApplicationBuilder` does today.
  `CreateBuilder(database) => Compose(database.ConnectionString)`.
- Test project: `Elarion.Testing.AspNetCore` replaces `Microsoft.Extensions.Hosting`. `Elarion.AspNetCore` comes with
  it, so the bootstrapper generates the endpoint map and `MapElarion` maps the module's `[HttpEndpoint]` routes.
- `InstallTests`: `AnItem_IsAddedAndListed_OverHttp` (`ResetAsync`, `POST` as `Admin`, `GET`, typed with the contract's
  records) and `AnAnonymousCaller_IsRefusedOverHttp` (`401`).
- `RequirementsTests` (new, every variant): builds the requirement list from `ReferenceHost.Compose("Host=unused").Services`
  (no `Build()`), renders `- **IOwnerDirectory**: required port; …` lines, and compares them with the block in the
  module's `README.md`, found as `SchemaTests` finds `web/`. The rendering lives in the template's test, where an author
  may reword it; the facts come from `ElarionHostRequirements`.
- `README.md`: "What a host gives it" holds the marker block, written once by hand in the template as the test would
  write it, followed by the hand-written extension point, permissions and schema lines. "The install test" mentions HTTP
  and the requirements test.
- `MissingPortTests`, `SchemaTests`: unchanged apart from the builder type.

### Tests in `tests/Elarion.Tests` (FR-001 to FR-006, FR-009, FR-010, FR-013, SC-003)

- `Testing/ElarionWebTestFixtureTests.cs`: a fixture on SQLite (always runs; the fixture is provider-neutral, and the
  template's job runs it on PostgreSQL) over a host composed by hand with `ElarionComposition.Compose`, as the test
  project has no bootstrapper: ASP.NET's package defaults and an endpoint map that calls a module's `MapEndpoints` hook.
  Cases: a client as a user is answered as that user; an anonymous client is no user; the next test scope after a
  client starts from a reset; a host with an authentication scheme of its own still sees the client's user; an
  overridden `ConfigurePipeline` is used; a builder that has the test server gets one; dispose stops the host; a
  client of a fixture not initialized is refused. The permission check over HTTP (`401`) runs in the template's install
  test, on generated code.
- `Hosting/ElarionHostRequirementsTests.cs`: a port provided and not, a capability provided and not, several handlers of
  one capability, a module switched off lists nothing, deterministic order; the start check's sentences unchanged.
- Composition-document tests: the `"capabilities"` array.
- `Templates/ModuleTemplateTests.cs`: the new file `RequirementsTests.cs`, the `Elarion.Testing.AspNetCore` reference,
  the README markers, the HTTP install test's routes.

### CI

- `ci.yml`'s module-template job already runs `dotnet test` on the created module, now with the HTTP and requirements
  tests (SC-001). The comment above the job names them.

### Docs

- `docs/capabilities/testing.mdx`: a section "A host the test composes, over HTTP" with the web fixture.
- `docs/concepts/modules.mdx` ("A packaged module from the template"): the HTTP install test, the requirements test and
  the README block.
- `docs/capabilities/hosting.mdx`: the start-check section names `ElarionHostRequirements` as the list the check reads;
  the composition document's excerpt gains `"capabilities"`.
- `docs/reference/packages.mdx`, `GLOSSARY.md` (web test fixture, host requirement, requirements test; the module
  template and reference host entries mention them), `CHANGELOG.md`, `docs/log.md` if a `.md` page changes.

## Choices and rejected alternatives

- **Default, not opt-in.** The template's module has `[HttpEndpoint]` handlers, so a reference host without HTTP leaves
  its routes untested. The cost is a test project on the ASP.NET shared framework, which a module's test project may
  carry; the module's own assemblies do not change.
- **`TestServer.CreateHandler(Action<HttpContext>)` for the caller**, rejected: a test authentication scheme selected by
  a header (it changes the host's authentication setup, and a header is a credential the host would accept from any
  client), and a middleware added by an `IStartupFilter` (it runs before the host's own middleware, but adds a code path
  to the host under test).
- **`WebApplicationFactory`**, rejected for this fixture: it needs an entry point, and a reference host has none. An
  application with a `Program` keeps using it with `ElarionTestFixture`.
- **A README block written by a test**, rejected alternatives: a hand-written list (the trial shows it falls behind),
  a generated file beside the README (one more file to find; the README is what a reader opens), and generating the
  list at build time from the module's manifest (the build knows the capability uses, but not the remedies, which are
  the composition's, and a generator writes no files).
- **One list for the check and the listing.** The start check reads `ElarionHostRequirements`, so what the README lists
  and what the host refuses cannot disagree.

## Coordination

- Spec 0052 adds a start-check sentence for a module's settings. Whichever change merges second makes it a host
  requirement (`Kind = Settings`) in `ElarionHostRequirements`, so it reaches the README block and the check alike.
- Spec numbers: 0055 is claimed in the session group's notes; renumber at merge if another change took it.
