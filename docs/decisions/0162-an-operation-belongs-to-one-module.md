---
type: Architecture Decision Record
title: "ADR-0162: An operation belongs to one module"
description: "Each operation records the module that declares it, on the bus and in every method of the schema; an operation name stays what it is on the wire (an inferred name is {module}.{handler} already, an explicit name is kept verbatim), and two modules that declare one name are the build error ELMOD019; the schema export takes a module and writes that module's operations and vocabulary only, the client generator run over that schema is the module's own client, and the composition document lists each module's operations on the wire."
status: stable
---
# ADR-0162: An operation belongs to one module

- Status: Accepted (implemented 2026-12-07)
- Date: 2026-12-07
- Related: [Packaged modules](../packaged-modules.md) (section 8.2, step 5 of section 13),
  [ADR-0161](0161-the-operation-wire.md) (the operation name is the URL),
  [ADR-0140](0140-the-module-model.md) (the module model and its membership rule),
  [ADR-0032](0032-frontend-contribution-model.md) (the vocabulary a client carries),
  [ADR-0163](0163-module-tooling.md) (the composition document),
  [spec 0034](../../specs/0034-operation-wire.md)

## Context

Step 5 of [packaged modules](../packaged-modules.md) asks for three things: a schema export filtered to one module,
the client generator's output per module (its operations and its vocabulary), and operation names prefixed by
module with a diagnostic when two modules collide. A packaged module's UI calls only its own module's operations
(section 8.2), so it ships a client of those operations, generated from a schema the suite's reference host exports.

Before this decision the bus knew no module per operation: the schema export wrote every operation of the host,
and only the capability vocabulary was grouped by module. The generator already reported two handlers with one
operation name as the warning `ELRPC003` and kept the first.

Operation names come from two places. A `[Handler]` without a name gets `{module}.{handler}`, the camel-cased module
and the handler's camel-cased name (`clients.createClient` for `CreateClient` in module `Clients`); a
`[Handler("invoices.create")]` names its operation itself, by resource as the permission does. On the operation wire ([ADR-0161](0161-the-operation-wire.md)) the
name is the URL and the generated client's member path.

## Decision

1. **The module is recorded per operation.** The generator writes the declaring module into each operation's client
   metadata (`HandlerClientMetadata.Module`), so the route on the bus carries it. A handler under no module has
   none.
2. **Operation names do not change.** The prefix the step asks for is the inferred name's, which already starts with
   the module. An explicit name is kept verbatim: it is part of the wire and of the client's surface, and a module
   whose operations are named by its resources (`invoices.create` in module `Invoicing`) keeps them.
3. **Two modules that declare one operation name are the build error `ELMOD019`,** naming the operation and both
   modules, with the remedy: rename the operation in one of them, for example by starting it with a resource of that
   module. Names compare without regard to case, as the bus keys them. A collision inside one module, or with a
   handler under no module, stays the warning `ELRPC003`.
4. **The schema names the module of each operation** (`"module": "Invoicing"` on the method), so a reader of the
   whole host's schema sees where an operation lives; OpenAPI tags each operation with it.
5. **The export takes a module.** `JsonRpcSchemaExportOptions.Module`, and `--module <name>` on the export tool, write
   the schema of that module alone: its operations, its entry in the capability modules with its exposed feature
   flags, its permissions, the roles its handlers require, its constants, and `"module"` at the top. The client-event
   topics carry no module and are exported whole. A module with no operation on the wire is refused, so a typo does
   not write an empty client.
6. **The per-module client is the generator run over that schema.** Nothing new is generated: the client of a module's
   schema is that module's operations and vocabulary, and it exports `rpcModule` with the module's name. Its default
   URL is the prefix of the host the schema was exported from, and the shell's transport overrides it in a composed
   application.
7. **The composition document lists each module's operations.** The bootstrapper's description of the composition
   ([ADR-0163](0163-module-tooling.md)) gains the names of each module's operations on the wire, and the document
   writes them as `operations`, sorted, for a module switched off too: they are what the build knows. A deployment
   addresses an operation by its URL (a proxy rule, a rate limit), and the document is where it learns which module
   brings which. An operation off the wire has no URL and is not listed. The field joins format 1, which has not
   shipped, so the format number stays.

## Rejected alternatives

- *Prefix every operation name with `{module}.`.* It would rename every explicitly named operation on the wire and in
  every client (`invoices.create` becoming `invoicing.invoices.create`), and a module's resource name would appear
  twice in a name that is now a URL. The inferred names already carry the prefix.
- *A rule or analyzer that an explicit name start with its module.* Resource-named operations are the documented
  convention, and the permission an operation requires by default is its name; a rule would force both to change.
- *A warning for a cross-module collision, as `ELRPC003` is.* The bus keeps one of the two handlers and the other
  module's client would call it: a packaged module installed beside another would silently answer for it.
- *A separate per-module client generator, or a module option on the existing one.* The schema already holds what a
  client needs; filtering it at the export keeps one generator and one input.
- *Format 2 of the composition document for the operations.* Format 1 has not shipped; a new number would make the
  first reader refuse a document only because a list was added.
- *Every operation on the bus in the document, MCP and connection operations included.* A deployment acts on URLs;
  the operations the wire does not serve have none.
- *Filtering the client-event topics by the module of their event type.* A topic is declared by the host
  (`AddElarionClientEvents`) and carries no module today; guessing one from a namespace would be a second membership
  rule.

## Consequences

- A packaged module's reference host exports `--module TimeTracking` and gets the module's own `rpc-schema.json`;
  the generator turns it into the client the module's UI package ships.
- A host that composes two modules declaring one name no longer builds; before, one module's handler was dropped
  with a warning.
- Open: the client-event topics of a module's schema are the host's; a topic with a module of its own is a later
  change. Whether a module's manifest type is assignable to the application's registry (packaged modules, section
  8.2) is unchanged by this decision.
