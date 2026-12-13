---
type: Specification
title: "Spec 0059: MCP tools and agents in an application published with Native AOT"
description: "An application published with Native AOT offers its operations as MCP tools and to agents, with the same tool input schemas a JIT build of it lists, and the packages say they are AOT-compatible."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-13T21:00:00Z }
status: draft
---
# Spec 0059: MCP tools and agents in an application published with Native AOT

## Intent

The [MCP transport](../docs/capabilities/transports/mcp.mdx) and [agents](../docs/capabilities/agents.mdx) describe each
operation as a tool whose input schema is the operation's request schema. Until now that schema was built in a way
Native AOT does not support, so an application published with Native AOT could not offer MCP tools or agents. After
this change it can, and its tools are described exactly as in a JIT build of the same application. The decision and
its rejected alternatives are in
[ADR-0208](../docs/decisions/0208-a-tool-s-input-schema-is-built-from-the-request-s-serializer-metadata.md).

## User scenarios

### An application published with Native AOT serves MCP tools (P1)

- Given an application whose operations are MCP tools, when it is published with Native AOT, then the publish reports
  no trimming or AOT warning from the MCP package.
- Given that native application, when an MCP client lists its tools, then each tool's input schema is the one a JIT
  build of the application lists, DataAnnotations keywords, member descriptions and requiredness included.
- Given that native application, when an MCP client calls a tool with arguments that break a request's
  DataAnnotations, then the call is refused as invalid.

### An application published with Native AOT has agents (P1)

- Given an application that defines agents and their runtime, when it is published with Native AOT, then the publish
  reports no trimming or AOT warning from the agent packages.
- Given that native application, when an agent's tools are built, then their input schemas are those of the
  operations' MCP tools.

## Requirements

- **FR-001**: An MCP tool's input schema MUST be built from the request's serializer metadata without reflection the
  metadata does not root.
- **FR-002**: An agent tool's input schema MUST be built the same way, and MUST equal the MCP tool's for the same
  operation.
- **FR-003**: In a JIT host the tool input schemas MUST NOT change.
- **FR-004**: Under Native AOT a request member's initializer MUST make it optional when Elarion's generated JSON
  metadata describes the request.
- **FR-005**: The MCP package and the agent packages MUST declare themselves AOT-compatible, and their builds MUST
  report no trimming or AOT warning.

## Success criteria

- **SC-001**: The repository's NativeAOT sample lists MCP tools whose schemas equal those of its JIT build.
- **SC-002**: An application with MCP and agents publishes with Native AOT with no trimming or AOT warning.

## Out of scope

- Emitting schema text from the source generator (rejected in ADR-0208).
- Running an agent turn in the NativeAOT sample: it needs the agent runtime and a model endpoint.
- Requests described by a hand-written `JsonSerializerContext` under Native AOT: an initializer they declare is not
  observed there.

## Decisions

- [ADR-0208](../docs/decisions/0208-a-tool-s-input-schema-is-built-from-the-request-s-serializer-metadata.md)
