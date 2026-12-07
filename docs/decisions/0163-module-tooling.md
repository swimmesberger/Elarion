---
type: Architecture Decision Record
title: "ADR-0163: The composition document, the module template and the reference to another module's implementation"
description: "The application writes its composition document with a composition command on an application command line that moves to Elarion core; Elarion.Templates creates a packaged module whose test project is its reference host with the install test; ELMOD018 reports a module's reference to another module's implementation."
status: stable
---
# ADR-0163: The composition document, the module template and the reference to another module's implementation

- Status: Accepted
- Date: 2026-12-07
- Related: [Packaged modules](../packaged-modules.md) (sections 4, 8, 9, 10 and 13, step 10),
  [ADR-0140](0140-the-module-model.md) (modules, contract assemblies, parts),
  [ADR-0143](0143-module-migration-streams.md) (a migration stream per module),
  [ADR-0150](0150-the-schema-snapshot-and-the-database-commands-live-in-the-application.md) (the commands live in the
  application), [ADR-0152](0152-one-composition-entry-and-generation-on-reference.md) (the composition entry),
  [ADR-0153](0153-required-ports-and-extension-points.md) (required ports and extension points),
  [ADR-0154](0154-test-support-and-required-data.md) (test support), [spec 0035](../../specs/0035-module-tooling.md)
- Amends: [ADR-0150](0150-the-schema-snapshot-and-the-database-commands-live-in-the-application.md) (where the command
  entry lives)

## Context

Step 10 of [Packaged modules](../packaged-modules.md) asks for three tools, once modules ship as packages and several
applications compose them:

1. **A composition document.** Section 9 proposes that "the bootstrapper writes a composition document at build
   (`elarion-composition.json`)" for the tool that deploys the applications: which modules at which version, which
   schemas to create, which configuration to check, which ports the host fills.
2. **A template** that creates a module passing the install test, in the layout of section 4: a contract assembly, the
   implementation with its own schema and migration stream, a test project, and a minimal UI stub (section 8).
3. **The analyzer** section 10 proposes for the boundaries row: a module's assembly references no other module's
   implementation.

Three facts shape the answers. A source generator cannot write a file outside the compilation. The implementations of
a required port are often registered by hand in `Program.cs`, which no generator sees. And the database commands
already run inside the application with `builder.RunElarionCommandAsync(args)` (ADR-0150), but that entry lives in
`Elarion.Migrations`, which a host without a migration plan does not reference.

## Decision

### 1. The composition document is written by the application

`dotnet run -- composition`, or `./MyApp composition` on the published application, writes `elarion-composition.json`
to the content root (`--output <file>`, or `-` for standard output). It is a command on the application command line,
like the database commands.

- **Two sources.** What the build knows, the bootstrapper describes: the generated `AddElarion` calls
  `ElarionComposition.Describe(elarion, new ElarionCompositionDescription { … })` with the host's assembly and every
  composed module in initialization order, each with its implementation, contract and part assemblies and their
  informational versions, its dependencies, whether it is switchable, its schema and its port types. The call is
  outside every switch, so a switched-off module is described. What the registrations add, the command reads from
  the `IServiceCollection` without building a provider: the implementations of each required port (non-keyed, as the
  start check counts them), the contributions to each extension point, the permission catalog per module, the feature
  flags per module, the scheduled jobs, the database kind. A module that configuration switches off is listed as off,
  with its build facts and without its registrations.
- **No database, no provider.** The command touches no infrastructure, so a pipeline runs it next to the build.
- **Deterministic.** Modules in initialization order, every list sorted ordinally, LF line endings, one line feed at
  the end, `+` kept in versions. No connection string, setting value or secret.
- **Format 1.** A top-level `format` number; a reader refuses one it does not know.
- **Not committed.** The informational version carries the commit, so the document changes with every commit. It is
  an output of the build, published with the application to the deployment tool. The repository ignores it.
- **Checked by** the tests of the command and of the generated description in `Elarion.Tests`. Its consistency is
  what the build and the start check already enforce (`ELMOD012`, the port check), so no separate check diffs it.
- **Left out of format 1:** settings (their definitions are registered through `Elarion.Settings` with no module, which
  core cannot read), the migration streams of the framework's own stores (core cannot see `MigrationStream`; a
  module's schema is in), and operation names, which belong to the wire work of step 5 and come in a later format.
  (Overtaken before format 1 shipped: [ADR-0162](0162-an-operation-belongs-to-one-module.md) adds each module's
  `operations` to format 1, since a field added to an unreleased format breaks no reader.)

### 2. The application command line moves to Elarion core

`RunElarionCommandAsync(this IHostApplicationBuilder, string[] args, CancellationToken)` moves from
`Elarion.Migrations` to `Elarion`, in the `Microsoft.Extensions.Hosting` namespace. It runs the `IElarionCommand`
(`Elarion.Abstractions.Hosting`) whose `Groups` contain the first argument, with an `ElarionCommandContext` that holds
the registrations, configuration, environment, arguments and output, and returns its exit code; otherwise `null`. The
composition registers the `composition` command; `AddElarionMigrations` registers the database commands once
(`db`, `migration`), so `Elarion.Migrations` references `Elarion.Abstractions`.

### 3. ELMOD018: a reference to another module's implementation

An assembly of a module (it declares an `[AppModule]`, or is a part or a contract assembly) that references an
assembly that declares another module, or a part of another module, gets a warning, once per such reference, at its
module declaration (`[assembly: ModulePart]`, `[assembly: ModuleContracts]`, or the first `[AppModule]` class),
reported at the end of the compilation:

> Assembly 'Acme.Orders' of module 'Orders' references 'Acme.Billing', an implementation assembly of module
> 'Billing'; reference the contract assembly of module 'Billing' instead, and leave its implementation to the host

- **Warning**, as `ELMOD002` and `ELMOD011` are; `TreatWarningsAsErrors` makes it an error.
- **The host is exempt**: the assembly that gets the bootstrapper composes implementations. So is an assembly under
  no module, such as a test project or a shared kernel.
- **A part may reference its own module's implementation.**
- **A contract assembly** that references `Elarion.Abstractions` alone runs no analyzer, so nothing checks its
  references; the template gives it that one reference.

### 4. `Elarion.Templates` and the `elarion-module` template

A template package, `PackageType` Template, with one template, `dotnet new elarion-module --name Contoso.TimeTracking`:

- The module is named after the last segment of the name (`TimeTracking`); its schema is that name in snake case
  (`time_tracking`), its operations' prefix in camel case (`timeTracking.addItem`), its UI package's name in kebab case
  under the first segment (`@contoso/time-tracking`).
- `src/{Name}.Contract`: `[assembly: ModuleContracts]`, request and response types, one `[RequiredPort]`
  (`IOwnerDirectory`) and one `[ExtensionPoint]` (`IItemRule`), on `Elarion.Abstractions` alone.
- `src/{Name}`: `[AppModule(…, Schema = …)]`, a SQL record, two handlers, and `Migrations/V1__create_items.sql`, the
  first step of its migration stream, on `Elarion` and `Elarion.Sql`.
- `tests/{Name}.Tests`: the module's **reference host**. It sets `<ElarionBootstrapper>true</ElarionBootstrapper>`,
  composes the module alone with `AddElarion`, the migrations, PostgreSQL, a stub of the required port and a grant for
  an administrator, on a generic host. **The install test** (as section 10 defines it, for the backend): through
  `ElarionTestFixture` and `PostgreSqlTestServer` the module migrates a fresh PostgreSQL database in its own stream,
  the host starts, and the module's handlers pass their tests. **The missing-port test:** without the stub the host
  does not start, with the sentence that names the module and the port. Tests that need the database skip without a
  container runtime.
- `web/` with `--ui`: the UI package, its manifest on the contribution kit gated by the module, its vocabulary written
  by hand until step 5 generates the module's client.
- Every project sets its properties inline and pins its package versions; no `Directory.Build.props`, no central
  package management, so each project reads alone. `--elarion-version` picks the Elarion version; its default is the
  version of the template package, written into `template.json` when the package is packed.
- `Elarion.Tests` instantiates the template from the repository with `dotnet new` and checks what it creates. Building
  it needs the packed packages and the install test a container runtime, so the CI job `module-template` packs,
  installs the template, creates a module, builds it, runs its tests against the packages of the same build, and
  type-checks its UI package against the repository's contribution kit.

## Rejected alternatives

**For the composition document:**

- *Written by the generator at build*, as section 9 proposed. A generator cannot write a file, and the build does not
  see the port implementations a host registers by hand.
- *An MSBuild target that runs the application after the build*, as the JSON-RPC schema export does. It costs a run of
  the application in every build, for a file only a release needs.
- *Committed and diffed in CI.* The versions change with every commit, so every commit would change it.
- *Versions read by reflection at run time.* The build knows them; reflection over the loaded assemblies is not
  trimming-safe and would describe what happens to be loaded, not what is composed.
- *The command in `Elarion.Migrations`.* It would need core's composition types, widen the SQL tier's dependency graph,
  and leave a host without migrations with no document.
- *Settings in format 1.* Core cannot read them without a dependency on `Elarion.Settings`; a later format can add them
  with a seam.

**For the command line:**

- *Two entries, one per package.* Two extension methods of the same name on the same builder make a host that
  references both ambiguous.
- *Keeping the entry in `Elarion.Migrations`.* A host without a migration plan could not write its composition
  document.

**For ELMOD018:**

- *An error.* The module rules that guard a boundary are warnings (`ELMOD002`, `ELMOD011`); a repository decides with
  `TreatWarningsAsErrors`.
- *A diagnostic per use of a type of the other module.* The reference is the fault; one diagnostic per reference says
  so once.
- *An MSBuild check of `ProjectReference` items.* It misses package references and needs the referenced projects'
  roles, which the compilation already has in the manifests.

**For the template:**

- *A template per project* (contract, module, tests). The install test needs all three; one template creates the shape
  section 4 describes.
- *A reference host project apart from the tests.* The module's test project is a host already once it sets
  `ElarionBootstrapper`; a suite's reference host, which composes several modules, is the suite's.
- *SQLite for the install test.* Section 10 names PostgreSQL, the database the scale tier assumes; the template's
  tests skip without a container runtime instead.
- *EF Core as the template's persistence tier.* The SQL tier needs no context, model or migrations tool and stays
  AOT-friendly; a module that wants EF Core swaps the tier and keeps the layout.
- *Building the created module inside `Elarion.Tests`.* It needs the packed packages and the install test a container
  runtime, which the test run does not have; the CI job does both.

## Consequences

- An application that calls `RunElarionCommandAsync` gets the composition document without a change; one that does
  not adds the line before `Build()`.
- **Breaking:** `RunElarionCommandAsync` is no longer in `Elarion.Migrations`. A host on the Web or Worker SDK has the
  namespace through its implicit usings.
- A package can add commands to the application command line through `IElarionCommand`.
- A module's reference to another module's implementation shows in its own build, before a host composes it.
- The bootstrapper of a host without `Elarion.JsonRpc` (a worker, a module's reference host) failed to compile because
  it wrote the MCP tool table; it now writes the table only when the host references `Elarion.JsonRpc`. The template
  found it.
- The document's format and the template evolve with the next steps: operation names and settings in the document,
  the generated client in the UI package.
