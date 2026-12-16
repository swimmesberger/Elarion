---
type: Review
title: "Framework review, December 2026: what to change if everything could change"
description: "An outside review of Elarion's concepts and direction at 0.5.1: what to keep, nine changes with their reasons (the ninth on modules as assemblies), how they relate to pages that already exist, and what the review did not verify. Nothing here is decided."
generated: { by: claude-code/claude-fable-5-2, at: 2026-12-05T19:15:00Z }
status: draft
stale_after: 2027-06-30
---

# Framework review, December 2026: what to change if everything could change

This page records the answer to one question, asked of a coding agent on 2026-12-05: looking at Elarion, its
concepts and its direction, what would you do differently if you could change everything, and why?

It is an opinion, kept so it is not lost. Nothing on it is decided. A point that is taken up becomes an ADR, and
a spec where it changes behavior; a point that is rejected is worth an ADR too when the reason would otherwise
have to be rediscovered.

**Basis.** The review read `README.md`, [Architecture](architecture.md), [Why Elarion](why-elarion.mdx), the
[decision index](decisions/index.md), `.github/instructions/framework.instructions.md`, the Billing sample and
parts of the concept pages on the handler pipeline and modules. It ran nothing. The figures are counts taken at
commit `9b0e8d3c` (version 0.5.1) and will drift.

## What stays

The central idea is right and is the part other frameworks do not have: one handler is the use-case boundary,
and generators project it onto every transport, the schema and the TypeScript client. With it stay `Result` and
`AppError` for expected failures, requirements and feature gates enforced in the handler pipeline instead of in
a transport, DataAnnotations as the one validation vocabulary that reaches every contract, the concrete
`DbContext` without a repository in front of it, the two event planes, and the scale tier as the test for every
default.

Points 1 to 8 are about how the scope is presented and versioned, and about how much the framework still asks
an application to repeat. Point 9 is about the module concept once a module is an assembly.

## 1. Say that the batteries are the product, and give each one a stability level

**Observed.** 75 public packages and about 128,000 lines of source, six months after the first commit. Beside
the application model there are CalDAV, CardDAV and WebDAV servers, an iCalendar reader with its own recurrence
engine, a vCard reader and writer, Elarion's own `.xlsx` writer, Typst rendering, Web Push, an installable-app
shell, TCP connections, device provisioning, and actors with three placement modes.

**The author's answer (2026-12-05).** The breadth is the intent: Elarion is meant as an opinionated,
batteries-included framework for real applications, in the way Laravel and Ruby on Rails are, and that is why
Typst, spreadsheets and the like are in it. The review had read the breadth as drift; under this positioning it
is the product, and the first draft of this point ("split the packages into two products") is withdrawn. What
remains of it is below.

**Why change.** `README.md` and [Why Elarion](why-elarion.mdx) do not say this. They lead with handlers,
generators and transports, so a reader meets the catalogue without the reason for it and reads it the way the
review did. Batteries-included frameworks also keep their batteries shallow and common (mail, storage, jobs, a
cache); a CalDAV server or a recurrence engine is deeper than what Rails or Laravel carry, and each has a long
tail of edge cases. With one version for everything, a break in a calendar package and one in `IHandler` are the
same release, and a 1.0 must promise all of it at once.

**Change.** State the positioning first, in `README.md` and on the landing page, with the test a battery must
pass to be included. Keep one release train, as Rails does, but give each package a stability level of its own
(stable, preview), so the application model can reach 1.0 while a young package still moves. The application
model is handlers, modules, the handler pipeline, transports, the TypeScript client, the EF integration, the
outbox and scheduling.

For actors, the framework's own rule says "if it sketches as a table with a version column, use the table".
Local and single-home placement fit that rule and the scale tier. Virtual shards
([ADR-0061](decisions/0061-virtual-sharded-actors.md)), role-affine routing and the role-holder proxy are where
a default grew instead of a seam being replaced; beyond single-home, the page should point to an actor system.

## 2. Make the host as thin as the documentation says it is

**Observed.** [`Program.cs` of the Billing sample](../samples/Billing/Billing.Api/Program.cs) is about 200 lines
with roughly 20 `AddElarion*` calls; the framework has about 120 distinct ones. The same `registerHandlers` delegate
is passed to JSON-RPC and to MCP. The telemetry source and meter names of five subsystems are listed by hand.
`AddBilling_ApplicationResiliencePolicies()` is a generated name the host must know. A branch on
`JsonRpcSchemaGeneration.IsRunning` exists because the schema export starts the host.

**Why change.** The guiding principle, "auto-detect application patterns, explicitly wire platform
capabilities", is right. But the generator already knows that a module's handlers carry `[RequirePermission]`,
`[Cacheable]` or `[Idempotent]`, and the host still has to remember the runtime of each one in a separate call.
That is a registration list again, one level up.

**Change.**

- One generated composition entry. It registers the default provider of every capability the composed modules
  use when its package is referenced, and it is a build error when a used capability has no provider.
- One call that adds every Elarion activity source and meter to an OpenTelemetry builder.
- The dispatcher is built once inside that entry, so no delegate is handed to each transport.
- Hosts carry no schema-generation branch. The first draft said "derive the schema from the compilation"; a
  later read of the tool withdrew that. The export starts the host because the set of operations depends on
  which modules the configuration enables and the schemas come from the JSON options composed in the container.
  The branch goes away another way: nothing the composition entry registers may touch infrastructure before
  the first request ([Next generation](next-gen.md), decision 7).

## 3. Remove the lists an application still maintains by hand

**JSON contexts.** Each module hand-writes a `JsonSerializerContext` with one `[JsonSerializable]` line per
request and response type, most with a `TypeInfoPropertyName`, and a `GetJsonTypeInfoResolver()` method on the
module. That is the "parallel model that drifts" the framework exists to remove. The diagnostic that reports a
type missing from every context, `ELRPC016`, is Info. The cause is real: a Roslyn generator cannot see another
generator's output, so Elarion's generator cannot feed the System.Text.Json one. The change is for Elarion's
generator to emit the type metadata of handler contracts itself. It is the most expensive item on this page. The
cheap step is to raise `ELRPC016` to an error and ship a code fix that adds the line. Since the generated tier
is the direction (point 6), this list is paid on the main path and is worth removing there.

**One resource vocabulary.** `CreateInvoice` names `"invoices"` three times: in `[RequirePermission]`, in
`[CacheInvalidate]` and in `audit.SetResource`. [ADR-0124](decisions/0124-commands-invalidate-the-queries-that-read-what-they-write.md)
already gives every operation its resources from the prefix of its name, for client-side invalidation. The same
declaration should be the default for the permission resource, the cache tag and the audit resource, with the
attributes left for the exceptions.

**A handler with no requirement.** A handler that declares no requirement is open unless the assembly or its
module carries `[ElarionAuthorizationDefaults]`, which makes every handler in scope require an authenticated
caller. That attribute is opt-in, so the unsafe state is the default one, and authentication is otherwise
whatever the host put on the route. The change is to make it the default without an attribute: a handler
requires an authenticated caller unless it is marked `[AllowAnonymous]`.

## 4. A handler pipeline with fixed stages and slots, not replaceable lists

**Observed.** The handler pipeline has 13 framework positions around the application's `[DecoratorList]`. The
transaction decorator is the one framework decorator an application lists itself. A named pipeline replaces the
default, so a pipeline that adds one decorator for bulk imports repeats every other one. Declaring a pipeline
means declaring an attribute class.

**Why change.** The request kind already says whether a unit of work is opened, and
[ADR-0003](decisions/0003-decorator-attachment-predicates.md) already lets a decorator decide where it attaches.
The list is then a second place where the order and the transaction can be got wrong.

**Change.** The transaction is a framework stage, driven by `ICommand` and `[NoTransaction]`. An application
decorator attaches to a named slot (before authorization, around the transaction, inside it) and keeps its
`AppliesTo` predicate. A handler adds a decorator to a slot; nothing is replaced or listed again.

## 5. One URL per operation as the default wire

**Observed.** JSON-RPC is the first-class transport: every operation is a `POST /rpc` with the method name in
the body. HTTP endpoints are a second, explicit declaration ([ADR-0031](decisions/0031-imperative-handler-transport-mapping.md)).

**Why change.** "Operations, not resources" is the valuable part, together with the generated client. The
envelope is not. One route for every operation loses per-route logs, metrics and rate limits, HTTP caching for
queries, and requests that can be read in a browser's network panel or a proxy log.

**Change.** The default wire is `POST /rpc/invoices.create`, and `GET` for an `IQuery`. The OpenAPI document
then follows from the same projection, and most first-party uses of `[HttpEndpoint]` disappear. JSON-RPC 2.0
stays as an adapter where its envelope earns its place: batches, connections and MCP.

**The author's answer (2026-12-05).** HTTP/2 is the baseline, so the wire needs no batch. A query is served under the
HTTP `QUERY` method (RFC 10008) rather than `GET`, and the host chooses the prefix where it maps the operations. Connections do not use
JSON-RPC today, which leaves MCP as its one remaining user; [Next generation](next-gen.md), decision 13, removes
JSON-RPC over HTTP on that ground, which the author confirmed.

## 6. Write each store once, on the tier the framework is heading for

**Observed.** There are two host tiers, EF Core and the EF-free SQL tier with generated mappers. 22 packages
reference EF Core, three of them named `.PostgreSql`; only the two SQL providers build on `Elarion.Sql`. An
EF-free host therefore has no outbox, no idempotency store, no scheduling claims, no audit trail and none of
the other stores.

**The author's answer (2026-12-05).** The first draft of this point called EF Core the realistic default and
proposed to make NativeAOT a side track. The author's direction is the opposite: EF Core is the outlier, the
generated SQL tier with its migrations is what should carry the batteries-included promise, and applications
should end up there. It is not there yet. The first draft is withdrawn, and with it the idea of reflection-based
JSON on the EF tier.

**Why change.** The published pages still say the reverse ("Elarion's persistence story is EF-model-first …
that default is not in question", on the SQL mapping page), and the packages follow the pages: every store was
written for EF. As long as that holds, choosing the SQL tier means giving up most of the framework, so nobody
can move.

**Change.** A store is written once, against the SQL session, and an EF host enlists its contexts in that
session, so one implementation serves both tiers and the EF store packages go. The tables come as steps of the
one migration plan. The pages say which tier is the direction. What the SQL tier must offer for querying before
it can be the recommended default is open. [Next generation](next-gen.md) has this as decisions 12 and 14 and
as its first open question.

## 7. Write ownership of entities by default, and module switches reconsidered

**Write ownership.** Shared data with module-private code ([ADR-0007](decisions/0007-data-is-platform-module-as-plugin.md))
is an honest choice. Its cost is that any module may write any table. [ADR-0107](decisions/0107-a-shared-entity-names-the-module-that-writes-it.md)
lets a shared entity name the module that writes it (implemented since as an opt-in). The change is to make that the checked
default: every entity has exactly one writing module, reads stay free. It gives most of what a bounded context
gives at a small cost, and it makes the graduation path of
[ADR-0008](decisions/0008-bounded-contexts-and-the-graduation-path.md) a small step.

**Module switches.** `Modules:{Name}:Enabled` obliges every generator and every new feature to make a module
disappear consistently from registration, validation, HTTP, JSON-RPC, MCP, jobs and consumers. That invariant is
paid for in every change. Unless applications ship editions from one build, composing a module by referencing
its assembly or not gives the same result at build time. This is a judgment call: it depends on whether a
deployment has ever turned a module off.

## 8. Slow the surface, not the code

**Observed.** 135 ADRs in six months, 32 with `status: draft`, several titled "proposed, implemented". 109
attributes and about 200 diagnostics.

**Why change.** "Decide, do not defer" produces decisions faster than applications can test them. Every
attribute and every diagnostic is public surface that a 1.0 must keep.

**Change.** Freeze the public surface of the application model, build two unrelated applications on it, and
remove what neither used. That is worth more than the next ten packages.

## 9. One module model, defined for the assembly case

This point answers a second question, asked the same day: the module was built as several namespaces in one
assembly, consuming applications increasingly need a module to be an assembly, and it is unclear whether
`[Service]`, kernel services, core modules, `DependsOn` and module contracts still hold together.

**Verdict.** The namespace module is sound on its own terms. The assembly-based module is half defined:
discovery works across assemblies, but membership, the boundary rules, service registration, the handler
pipeline and the unit of work are still decided per compilation. Two module systems share one attribute.

**Observed.**

1. **Membership is decided two ways.** The manifest carries modules, RPC methods, HTTP endpoints, module
   endpoints, permissions, roles, flags, variants and settings, and the bootstrapper matches them to a module by
   the longest namespace prefix across assemblies. Services and the registrations of handlers, jobs and
   consumers are aggregated only inside the assembly that declares the `[AppModule]`. A `[Service]` in a
   module's provider or companion assembly is therefore a kernel service of that assembly: pulled by the host,
   and never gated with the module it belongs to.
2. **The boundary rules stop at the assembly edge.** `ModuleBoundaryAnalyzer` collects the modules of the
   current assembly only and returns early when it finds fewer than two. With one module per assembly,
   `ELMOD002` and `ELMOD008` never fire. `[ModuleContract]` then decides nothing: whatever is `public` is the
   export, a handler's request type and a service interface included.
3. **`DependsOn` orders but does not guard.** It is a string. It does not switch a consumer off with its owner,
   so a consumer of a disabled module's contract fails when it is resolved, and the review found no check at
   start for an enabled module whose dependency is disabled. Across assemblies nothing asks for the declaration
   any more, although the reference to the contract assembly already states the dependency.
4. **`Kind = Core` fuses three properties:** always enabled, initialized first, and "its contracts need no
   `DependsOn`". [Packaged modules](packaged-modules.md) already says that which modules are always on is the
   application's decision, which an attribute written by the module's author cannot express.
5. **The handler pipeline is compiled into the handler's assembly.** The decorator list is read from that
   assembly's own attributes, its module and the handler. Every module assembly repeats
   `[assembly: DefaultPipeline]`, and a host cannot put its logging or tenancy decorator around the handlers of
   a packaged module. The review found no host-side hook for it.
6. **The unit of work names one `DbContext`.** `AddElarionUnitOfWork<TDbContext>` removes any other
   `IUnitOfWork` registration. The outbox, auditing and actor snapshots are registered against one context type
   too. A module with a context of its own needs a transaction that belongs to the connection.
7. **Four categories live outside every module:** the shared kernel, kernel services, platform capabilities and
   core modules. [ADR-0135](decisions/0135-the-host-registers-the-kernel-services-with-one-generated-method.md)
   reports an application that registered 31 kernel services by hand, so that space is large in practice. Each
   assembly with kernel services also needs its own registration method and its own call in the host, which is
   a list in the host again.

**Why change.** The namespace module was the first implementation, and the rules were written for it:
location inside one compilation decides ownership, visibility and gating. The assembly case is the stronger
one, since the compiler enforces its boundary, and the rule for seams applies to the module too: design for the
strongest intended implementation and let the weaker one give the closest semantics. Today it is the other way
round, and the packaged-modules steps assume answers to points 1 to 3 that no ADR has given.

**Change.** Define the module once, for the assembly case. A namespace module is then the same model, with an
analyzer in place of the compiler.

- **Membership is explicit.** An assembly states which module it is part of, which generalizes
  `[ModuleEndpoints("X")]`. Its services, jobs and consumers register with that module and are gated with it. A
  `[Service]` is a kernel service only when its assembly belongs to no module and its namespace lies under none.
- **One export rule.** Inside an assembly: `[ModuleContract]` and the analyzer, as today. Across assemblies: the
  contract assembly is the export, and a public type in an implementation assembly is a diagnostic. Handlers
  and their request and response types can already be `internal`.
- **Dependencies are derived.** A module that references a contract of another module depends on it. The
  generator derives `DependsOn` from that, so the string and `ELMOD008` go away. An enabled module with a
  disabled or uncomposed dependency fails at start with one sentence that names both, as packaged modules
  propose for required ports.
- **Always-on is the host's decision.** The host's composition says which modules cannot be disabled. Order
  comes from dependencies alone, so `Kind` is no longer needed, and a contract of an always-on module is declared
  like any other.
- **Two pipeline layers.** A module owns its decorators. The host contributes application-wide ones to fixed
  slots at composition (point 4), so they wrap every handler, whichever assembly compiled it.
- **The transaction belongs to the connection.** `IUnitOfWork` is registered for the connection; contexts and
  the framework's stores enlist in it, which is the direction of
  [ADR-0015](decisions/0015-ef-core-transaction-participation.md).
- **Fewer categories outside modules.** With assemblies as the unit there are two: a library that belongs to no
  module (the shared kernel and its services), and what the host provides (platform capabilities). The always-on
  module is a host decision, not a kind.

The first three are a precondition of the steps in packaged modules and are worth one ADR before step 4 there.

## How this relates to pages that already exist

- [Packaged modules](packaged-modules.md) proposes modules that own their data in a schema of their own and
  ship from a module suite outside Elarion. That is the same direction as point 7 for packaged modules, and it
  keeps ADR-0007 for application modules, where point 7 would still apply. Its rule "extract on second demand"
  is a candidate for the test a battery must pass (point 1).
- [ADR-0112](decisions/0112-elarion-ships-ui-components.md) proposes that Elarion ships UI components. Under the
  batteries-included positioning that fits; it is one more package that needs a stability level of its own.
- The calendar, contact and DAV packages are format and protocol libraries, not packaged modules. Point 1 does
  not say they are wrong to exist, only that a 1.0 of `IHandler` should not have to wait for them.

## Not verified

- What happens when a host omits a registration, and why the schema export starts the host, were open when
  this page was written. Both were read from source afterwards; the answers are in
  [Next generation](next-gen.md), section 2 and decision 7. Two omissions fail open: a missing unit of work
  behind the outbox, and a missing audit trail.
- Whether any consuming application turns a module off in a deployment.
- The packaged-modules page was read in sections 1 to 7 and 11 to 14, not the sections on the user interface
  and the suite.
- How a second `DbContext` enlists in the unit of work today, and which context the outbox and `[Idempotent]`
  use for a handler of a module with a context of its own.
- That no start-up check and no host-side pipeline hook exist: the review searched for them and found none,
  which is weaker than proof.
- Point 9 was read from the generators' source and the published pages; no module in an assembly of its own
  was built to confirm it.
- Counts were taken with `grep` and `wc` and are approximate.

## Sources

- `README.md`, [Architecture](architecture.md), [Why Elarion](why-elarion.mdx), the
  [decision index](decisions/index.md), `.github/instructions/framework.instructions.md`
- The Billing sample: [`Program.cs`](../samples/Billing/Billing.Api/Program.cs),
  [`CreateInvoice.cs`](../samples/Billing/Billing.Application/Modules/Invoicing/Handlers/CreateInvoice.cs),
  [`InvoicingJsonContext.cs`](../samples/Billing/Billing.Application/Modules/Invoicing/InvoicingJsonContext.cs),
  `Billing.Application/Pipeline/Pipelines.cs` (removed since, with [ADR-0146](decisions/0146-pipeline-stages-and-slots.md))
- [Decorator pipelines](concepts/decorator-pipelines.mdx), [Modules](concepts/modules.mdx)
- [ADR-0007](decisions/0007-data-is-platform-module-as-plugin.md),
  [ADR-0014](decisions/0014-cross-assembly-generator-composition.md), and the ADRs linked in the points above
- `src/Elarion.Generators/AnalyzerReleases.Unshipped.md` for the diagnostics
- For point 9: [Services](concepts/services.mdx), [Solution structure](concepts/solution-structure.mdx),
  [Cross-module communication](concepts/cross-module-communication.mdx), [Packaged modules](packaged-modules.md),
  [ADR-0135](decisions/0135-the-host-registers-the-kernel-services-with-one-generated-method.md), `GLOSSARY.md`,
  and in `src/`: `Elarion.Generators/ModuleBoundaryAnalyzer.cs`, `Elarion.Generators/ElarionManifest.cs`,
  `Elarion.Generators/HandlerRegistrationGenerator.Pipeline.cs`,
  `Elarion.EntityFrameworkCore.UnitOfWork/UnitOfWorkServiceCollectionExtensions.cs`
