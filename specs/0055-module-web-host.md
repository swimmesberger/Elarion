---
type: Specification
title: "Spec 0055: a packaged module's HTTP in its reference host, and its host requirements listed"
description: "Elarion.Testing.AspNetCore adds ElarionWebTestFixture, the test fixture of a web host served in memory, whose clients call the host's mapped routes as a given caller; the module template's reference host becomes one and its install test calls an endpoint over HTTP; and a module's host requirements (required ports, the providers of the capabilities its handlers use) are listed before start, in the README the requirements test keeps current and in the composition document."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-13T14:00:00Z }
status: stable
---
# Spec 0055: a packaged module's HTTP in its reference host, and its host requirements listed

This spec changes the [test fixture](../docs/capabilities/testing.mdx) ([ADR-0154](../docs/decisions/0154-test-support-and-required-data.md)),
the `elarion-module` template ([ADR-0163](../docs/decisions/0163-module-tooling.md), [spec 0035](0035-module-tooling.md),
[spec 0051](0051-module-template-ui-client.md)) and the [composition document](../docs/capabilities/hosting.mdx#the-composition-document).
How it is built is in the [plan](0055-module-web-host.plan.md).

Today the template's reference host is a host without HTTP, so a module's `[HttpEndpoint]` routes and the routes its
`MapEndpoints` hook maps are never called in its tests. A module whose handler is `[Auditable]` needs an audit trail
from every host that composes it; the start check refuses a host without one, but nothing says so before a host tries.

## Intent

A packaged module's author tests the module's HTTP surface in the same reference host as its handlers: the test fixture
has a web variant that serves the host in memory, maps every Elarion route, and hands out HTTP clients that call as a
given caller. The template's reference host is that variant, and its install test calls an endpoint. Whoever composes
the module reads, before starting a host, what the module needs from it: every required port and the provider of every
capability its handlers use. The template's README lists them in a block the requirements test writes from the
reference host's composition, so the list cannot fall behind the code, and the composition document of any host lists
the capabilities each module uses and whether the host provides them.

## User scenarios

### A module's endpoints answer in its reference host (P1)

- Given a host composed on a `WebApplicationBuilder` by a subclass of `ElarionWebTestFixture`, when the fixture starts,
  then the host is served in memory, without a port, and every Elarion route is mapped: the composed modules'
  `[HttpEndpoint]` routes, their `MapEndpoints` routes, and the operation wire.
- Given the started fixture, when a test calls `CreateClient(user)` and sends a request to a module's route, then the
  module's handler runs with `user` as its caller, and the response is the one the transport maps the result to.
- Given `CreateClient()` without a caller, when the request reaches a handler that needs a permission, then the response
  is `401 Unauthorized`.
- Given a test that called the host over HTTP, when the next test of the class opens a test scope, then the scope starts
  from a test reset, as after any test that committed.
- Given a fixture whose host registers authentication of its own, when a client of the fixture sends a request without
  credentials of that scheme, then the caller is still the client's `user`.
- Given a subclass that maps its pipeline itself (authentication, its own middleware), when the fixture starts, then the
  fixture uses that pipeline in place of its default.

### The module template tests its HTTP surface (P1)

- Given a module created with `dotnet new elarion-module`, when its tests run with a container runtime, then the install
  test adds an item with `POST /{module}/items` as the administrator, lists it with `GET /{module}/items/{owner}`, and an
  anonymous `POST` is refused with `401`.
- Given the same module, then its missing-port test and, with `--ui`, its schema test still pass without a database.

### A module's host requirements are listed before start (P1)

- Given a module created with `dotnet new elarion-module`, then its `README.md` lists, under "What a host gives it", the
  required port `IOwnerDirectory`, in a block the requirements test writes.
- Given a handler of that module made `[Auditable]`, when the module's tests run, then the requirements test rewrites
  the block to list `IAuditTrail`, naming the handler and the remedy (`reference Elarion.Auditing.PostgreSql`), and fails
  once, saying the README changed; the next run passes.
- Given a README whose block matches the composition, when the tests run, then the requirements test passes and leaves
  the file as it is.
- Given a README without the block, when the tests run, then the requirements test fails, saying where to put the
  markers, and writes nothing.
- Given the reference host, when the requirements test runs, then it needs no database and starts no host.

### The composition document says what a host must provide (P2)

- Given a host composing a module with an `[Auditable]` handler and a host that references `Elarion.Auditing.PostgreSql`,
  when `dotnet run -- composition` writes the document, then the module's entry lists the capability `Auditing`, its
  service `Elarion.Abstractions.Auditing.IAuditTrail`, the handlers that use it, and `"provided": true`.
- Given the same host without an audit trail, then the entry says `"provided": false`, and the command still writes the
  document.

## Requirements

- **FR-001**: A new package `Elarion.Testing.AspNetCore` MUST provide `ElarionWebTestFixture`, a test fixture
  (`ElarionTestFixture`) whose subclass composes the host on a `WebApplicationBuilder` it returns from
  `CreateBuilder(ElarionTestDatabase)`.
- **FR-002**: `ElarionWebTestFixture` MUST serve the host in memory, open no network port, and start it before it
  migrates the test database, as `ElarionTestFixture` does.
- **FR-003**: The default pipeline MUST add Elarion's middleware and map every Elarion route (`UseElarion`,
  `MapElarion`); a subclass MUST be able to replace the pipeline by overriding `ConfigurePipeline(WebApplication)`.
- **FR-004**: `CreateClient(ClaimsPrincipal? user = null)` MUST return an `HttpClient` whose requests reach the
  in-memory host with `user` as the request's caller, anonymous without one, whatever authentication the host
  registers; it MUST NOT add a credential to the request that the host could accept from another client.
- **FR-005**: Creating a client MUST count as a test that commits: the next test scope of the fixture MUST begin with a
  test reset.
- **FR-006**: `BeginScopeAsync`, `ResetAsync`, `RunInScopeAsync`, `SeedAsync`, `Services` and `Statements` MUST work on
  `ElarionWebTestFixture` as on `ElarionTestFixture`, and disposing the fixture MUST stop the host and dispose its
  clients' server.
- **FR-007**: The module template's reference host MUST be an `ElarionWebTestFixture`, composed on a
  `WebApplicationBuilder` that reads no configuration file or environment variable of the machine, and its test project
  MUST reference `Elarion.Testing.AspNetCore`.
- **FR-008**: The template's install test MUST call the module's `[HttpEndpoint]` routes through `CreateClient`: an item
  added and listed as the administrator, and an anonymous `POST` refused with `401`.
- **FR-009**: `Elarion` MUST provide `ElarionHostRequirements.Of(IServiceCollection, string module)`, which lists the
  host requirements of a composed module from the host's registrations without building a provider: each required port,
  and each capability its handlers use that names a provider the host registers, with the service, the handlers that
  use it, the remedy the start check names, and whether the registrations provide it.
- **FR-010**: The start check MUST refuse exactly the host requirements `ElarionHostRequirements` reports as not
  provided, with the sentences it uses today.
- **FR-011**: The template MUST include a requirements test that, without a database and without starting the host,
  writes the module's host requirements between the markers `<!-- elarion:host-requirements -->` and
  `<!-- /elarion:host-requirements -->` of `README.md`: it MUST pass when the block matches, MUST rewrite the block and
  fail once when it does not, and MUST fail without writing when the markers are missing.
- **FR-012**: The block MUST name each requirement's service, why the module needs it (the required port, or the
  handlers and what they declare) and the remedy, one line each, in a deterministic order.
- **FR-013**: The composition document SHOULD list, per module, the capabilities its handlers use that name a provider:
  `"capabilities": [{ "capability", "service", "handlers", "provided" }]`, sorted, in format `1`.
- **FR-014**: The published testing, packaged-module and hosting pages, the package reference, the glossary and the
  template's README MUST describe the web fixture, the requirements test and the listed host requirements.

## Success criteria

- **SC-001**: A module created from the template calls its own HTTP endpoint in its install test, and passes with a
  container runtime, as the CI's module-template job runs it.
- **SC-002**: Making one of the template module's handlers `[Auditable]` changes its README's list of host requirements
  in the next test run, without editing the README by hand.
- **SC-003**: A module that maps a route in `MapEndpoints` is called over HTTP in a test of the framework through the
  web fixture.

## Out of scope

- A `WebApplicationFactory` over an application's `Program`: an application with an entry point keeps using it, as the
  testing page shows; the web fixture is for hosts a test composes.
- Real sockets, TLS, HTTP/2 and WebSockets through the in-memory server.
- The settings requirement of [spec 0052](0052-module-settings.md): when it lands, a module that declares settings is a
  host requirement too, listed by the same `ElarionHostRequirements`; whichever change merges second adds it.
- Listing requirements the module cannot know: the database (every host names one; a module that names the database it
  is written for lists it since [spec 0060](0060-module-database.md)) and the web host itself.
- Packing the README into the module's NuGet package.

## Decisions

- [ADR-0154](../docs/decisions/0154-test-support-and-required-data.md): the test fixture this extends.
- [ADR-0152](../docs/decisions/0152-one-composition-entry-and-generation-on-reference.md): capability uses and the start
  check the requirements come from.
- [ADR-0163](../docs/decisions/0163-module-tooling.md), [ADR-0202](../docs/decisions/0202-a-module-s-reference-host-exports-its-schema-in-a-test.md):
  the reference host and the test that writes a committed file, which the requirements test follows.
