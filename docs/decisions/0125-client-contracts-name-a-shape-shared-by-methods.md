---
type: Architecture Decision Record
title: "ADR-0125: A client contract names a shape that several methods share"
description: "Records in several methods, modules included, declare [ClientContract(\"Name\")]; the export checks that their wire schemas are equal and fails otherwise, and the generated client emits one named type and one Zod schema that every such position references (proposed, not implemented)."
status: draft
---
# ADR-0125: A client contract names a shape that several methods share

- Status: Proposed
- Date: 2026-11-29
- Related: [ADR-0085](0085-handler-declarations-are-projected-not-copied.md) (declarations projected into the schema),
  [ADR-0008](0008-bounded-contexts-and-the-graduation-path.md) (module isolation),
  [ADR-0100](0100-the-schema-exports-constants-presets-and-limits.md) (schema exports next to a method)

## Context

### What happens today

- **The export writes every method's schemas inline.** `JsonRpcSchemaExporter` builds each method's `params` and
  `result` on its own (`$ref`s stay inside one method), so a CLR record used by two methods appears twice in
  `rpc-schema.json`. Two structurally identical records in two modules appear twice as well; the schema cannot tell the
  two cases apart.
- **The generated client names no shape.** `rpc-types.ts` declares `RpcMethods` with anonymous object types per method;
  `rpc-schemas.ts` builds one Zod schema per method. The same record used by two methods becomes two anonymous types
  that TypeScript happens to treat as assignable while they are equal, and nothing in the output says they are meant to
  be. When one side gains a member, both still compile; a component typed against one of them quietly stops fitting the
  other.
- **Module isolation allows a shared record but costs a shared kernel.** `ModuleBoundaryAnalyzer` (`ELMOD002`) is
  location-based: a type under no `[AppModule]` namespace may be used by any module, a type owned by another module only
  through a `[ModuleContract]`. So one record in the shared kernel used by two modules' contracts is allowed, but it
  pulls a module's DTO out of the module, and each module's source-generated JSON context must list it with its own
  `TypeInfoPropertyName`. Two modules that only *want* the same wire shape, with their own records, are not connected at
  all.

### What an application does about it

One consuming application has two modules with the same approval workflow (incoming and outgoing invoices). The
web reads both with one set of components, so it derives neutral types from one module's anonymous result types and
asserts the other module's results against them with a compile-time `Conforms<A, B>` tuple; the server keeps the two
modules' DTOs equal by a code comment. Request params have no such guard, so a request DTO that drifts is found at run
time.

## Decision (proposed)

### 1. `[ClientContract]`

`ClientContractAttribute(string name)` in `Elarion.Abstractions`, on a record or class that crosses a JSON transport:

```csharp
namespace App.Modules.IncomingInvoices;
[ClientContract("ApprovalInfo")] public sealed record ApprovalInfo(…);          // module-internal record

namespace App.Modules.OutgoingInvoices;
[ClientContract("ApprovalInfo")] public sealed record OutgoingApproval(…);       // another module's own record
```

- The name is the client's type name (PascalCase), unique per schema.
- Each module keeps its own record, so nothing leaves a module and `ELMOD002` has nothing to say. The attribute is a
  promise about the wire, not a shared CLR type.
- It may sit on a request type, a response type or a nested member type. Nested records that should be named too
  carry their own attribute; an unnamed nested record stays part of the contract's shape.

### 2. The export checks the promise

The exporter collects, per name, the schema of every type that carries it, normalizes each (key order, `$ref`s
resolved), and **fails the export** when two differ, naming both types and the first differing path. Equal means
equal on the wire: member names, types, nullability, `required`, constraint keywords, `x-elarion-*` markers. This turns
the hand-written `Conforms` guard into a build-time check that covers params as well as results.

It writes the shape once, in a new top-level `contracts` block, and marks each position that uses it:

```json
"contracts": { "ApprovalInfo": { "type": "object", "properties": { … } } },
"methods": { "invoices.get": { "result": { "properties": { "approval": { "x-elarion-contract": "ApprovalInfo", … } } } } }
```

The method schemas stay complete (the marked node keeps its inline schema), so a consumer that ignores `contracts`
reads the schema as before. Without any `[ClientContract]`, the schema is byte-identical.

### 3. The generated client names it

- `rpc-types.ts` emits `export interface ApprovalInfo { … }` once, and every marked position references it, in params
  and results alike: `RpcMethods['invoices.get']['result']['approval']` *is* `ApprovalInfo`.
- `rpc-schemas.ts` emits one `approvalInfoSchema` and references it from every marked position.
- A component takes `ApprovalInfo`, and both modules' calls fit it by construction.

### 4. Compile-time help

A generator check in the host (where every module's handlers are known, as for `ELRPC003`) reports two types with the
same contract name whose public members differ by name or CLR type, so most drift is found before an export runs. The
export check stays authoritative, because only the wire schema knows nullability and constraints.

## Consequences

- Two modules can share a client shape without sharing a CLR type, so module isolation and the shared-kernel JSON
  registration stay as they are.
- The check is on the wire schema, so a difference the web would notice is never silent; one that does not reach the
  wire (a method, an attribute the exporter ignores) is not a difference.
- The schema gains one optional block and one marker; the client gains named types only where a contract is declared.
- Contract names are a new global namespace in the client; a collision between two unrelated shapes fails the export
  with both types named, which is the right outcome.

## Rejected alternatives

- **Name every record by its CLR name** (emit `$defs` for all types). Every DTO becomes a public client type with a name
  chosen for C#; two modules' `Response` records collide; and the generated output changes for every application.
- **A shared C# interface that both records implement, exported as a TypeScript interface.** It checks member names and
  CLR types at compile time, but not nullability, `required` or constraints, and the interface must live in the shared
  kernel. It can be offered as a convenience on top (an interface carrying `[ClientContract]` whose implementers inherit
  the name); the wire check is still what makes it safe.
- **Move the record to the shared kernel and have the generator deduplicate by CLR type.** It works only when the two
  modules can agree on one CLR type, forces DTOs out of their modules, and still leaves structurally equal records in
  two modules unconnected.
- **Structural deduplication by the generator** (emit one type for every pair of equal schemas). Equal today is not
  meant-to-be-equal; two shapes that happen to match would be welded together and split again on the next change.
