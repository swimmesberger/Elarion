---
type: Architecture Decision Record
title: "ADR-0208: A tool's input schema is built from the request's serializer metadata"
description: "MCP tools and agent tools build their input schema at run time from the request's JsonTypeInfo, with the one schema builder rpc-schema.json uses, reading attributes only through the members the metadata roots; over Elarion's generated JSON metadata that is trimming- and AOT-safe, so Elarion.AspNetCore.Mcp and Elarion.Agents are AOT-compatible. The generator does not emit schema text."
status: draft
---
# ADR-0208: A tool's input schema is built from the request's serializer metadata

- Status: Proposed
- Date: 2026-12-13
- Related: [ADR-0027](0027-declarative-request-validation.md), [ADR-0082](0082-requiredness-comes-from-nullability-in-both-directions.md),
  [ADR-0184](0184-a-request-members-initializer-is-read-from-source.md)
- Amends: [ADR-0207](0207-an-agent-runs-the-application-s-operations-for-the-signed-in-user.md), decision 2

## Context

An MCP tool and an agent's tool describe their input with the JSON Schema of the operation's request, built by the
schema builder `rpc-schema.json` uses, so the three agree on requiredness, the DataAnnotations keywords (ADR-0027) and
the upload members. That builder was marked as not trimming- or AOT-safe as a whole, so `Elarion.AspNetCore.Mcp` and
`Elarion.Agents` were not AOT-compatible: an application published with Native AOT could not offer MCP tools or
agents. ADR-0207 left compile-time schemas as a follow-up.

Most of the builder does not need reflection. `JsonSchemaExporter` works on `JsonTypeInfo`; a member's attributes come
through `JsonPropertyInfo.AttributeProvider`, which Elarion's generated JSON metadata fills with
`typeof(T).GetProperty("…")`, a call the trimmer follows, so the member and its attributes stay; and a request member's
initializer is answered by the generated metadata itself (`IJsonMemberInitializers`, ADR-0184). Two things in it did
need reflection: the fallback to `DefaultJsonTypeInfoResolver` when the options have no resolver, and the probe that
constructs an instance to observe an initializer that metadata of another resolver says nothing about.

## Decision

1. **One builder, entered through metadata.** The schema builder gains an entry that takes the request's
   `JsonTypeInfo` (`RpcMcpInputSchema.Build(JsonTypeInfo, …)`), and the MCP server and the agent tool catalogue build
   their tools through it, from the serializer options their calls are read with. The entry reads nothing the metadata
   does not root and is trimming- and AOT-safe; the entry by `Type` stays, marked, for callers whose options may lack
   a resolver.
2. **The initializer probe needs dynamic code.** Where dynamic code runs, a request member that metadata of another
   resolver describes is still probed, as before, so a JIT host's schemas do not change. Under Native AOT the probe is
   skipped: only generated metadata, which answers it, says whether an initializer makes a member optional.
3. **The packages are AOT-compatible.** `Elarion.AspNetCore.Mcp`, `Elarion.Agents`, `Elarion.Agents.Copilot` and
   `Elarion.Agents.PostgreSql` set `IsAotCompatible`; their remaining serializer calls go through `JsonTypeInfo`. The
   NativeAOT sample (`samples/Notebook`) serves its operations as MCP tools, and its smoke test checks the native
   binary's tool schemas: the same as a JIT build's.

## Consequences

- An application published with Native AOT offers MCP tools and agents. Its tool schemas are those of a JIT build of
  the same application.
- A request described by a hand-written `JsonSerializerContext` loses, under Native AOT only, the observed
  initializers: a non-nullable member whose only default is an initializer is listed as required. The same holds for
  `rpc-schema.json` already (it is exported from a JIT build), and the schema-generation page says how to declare such
  a member.
- The schema is still built at run time, once per tool at startup, not read from generated text.

## Rejected alternatives

- **The generator emits each tool's input schema as JSON text** into the MCP metadata table. Truly compile-time, but
  it reimplements the builder in Roslyn: requiredness from nullability and defaults, the DataAnnotations keywords and
  their formatted error messages (which a custom `ValidationAttribute` only produces at run time), upload and file
  members, `$ref` for a type reached twice, enum spellings and naming from the serializer options. Two builders would
  drift, and the tool schema would stop being the one `rpc-schema.json` carries.
- **Read the schema from the build-time `rpc-schema.json`**, shipped next to the application. It holds the same
  schemas, but it is written by an optional build step that runs the application, so MCP and agents would depend on
  that step, and on its output being present at run time.
- **Suppress the warnings and keep the builder as it was.** The fallback resolver and the probe would fail under Native
  AOT with no warning at build time.
