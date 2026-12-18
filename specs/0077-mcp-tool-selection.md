---
type: Specification
title: "Spec 0077: MCP serves the operations the host chooses"
description: "The host chooses the operations its MCP server serves with the tool selection agents have, by module, client tag and name minus exclusions; a host that serves MCP without a selection, or with a selection that names what the composition does not declare, fails its start."
status: stable
---
# Spec 0077: MCP serves the operations the host chooses

## Intent

The baseline is the published page [MCP server](../docs/capabilities/transports/mcp.mdx): a host that references
`Elarion.AspNetCore.Mcp` serves every operation whose transports include `HandlerTransports.Mcp`, which is every
operation by default, and [Agents](../docs/capabilities/agents.mdx), where an agent's tool selection chooses its
operations. A developer who serves MCP decides after this change which operations an MCP client sees, in the host, with
the same tool selection an agent has: `UseMcp(mcp => mcp.Module("Billing").Except("invoices.purge"))`. An operation
nobody chose is not a tool, a module added later adds no tool by itself, and a selection with a misspelled name fails
the start instead of exposing what it meant to keep off
([ADR-0234](../docs/decisions/0234-mcp-serves-the-operations-the-host-chooses.md)).

## User scenarios

### A host chooses a module's operations for MCP (P1)

Given a module `Billing` with the operations `invoices.list` and `invoices.purge`, a module `Notes` with `notes.list`,
all with the default transports, and a host that calls `UseMcp(mcp => mcp.Module("Billing").Except("invoices.purge"))`,

- When an MCP client lists the tools, then it gets `invoices_list` and no other tool.
- And when it calls `notes_list` or `invoices_purge`, then the server answers that the tool is unknown and no handler
  runs.

### A host that serves MCP without a selection (P1)

Given a composed module with an operation that may be on MCP and a host that references `Elarion.AspNetCore.Mcp` and
chooses no operation,

- When the host starts, then the start fails with a message that names `UseMcp` and `Module`, `Tag` and `Operations`.

### A misspelled name in a selection (P1)

Given a host that calls `UseMcp(mcp => mcp.Module("Billing").Except("invoices.purg"))`,

- When the host starts, then the start fails with a message that names `invoices.purg`.

Given an agent whose selection is `Module("Biling")`,

- When the host starts, then the start fails with a message that names `Biling` and the agent.

### A module switched off by configuration (P2)

Given a host that chooses `Module("Billing")` and configuration with `Modules:Billing:Enabled = false`,

- When the host starts, then it starts, and an MCP client lists no tool of `Billing`.

### A module withholds an operation from MCP (P2)

Given an operation `invoices.export` in `Billing` with `Transports = HandlerTransports.Rpc`,

- When the host chooses `Module("Billing")`, then `invoices.export` is not a tool.
- And when the host chooses `Operations("invoices.export")`, then the start fails with a message that names
  `invoices.export` and says that its transports exclude MCP.

### A host chooses operations by client tag (P2)

Given operations with `[ClientTag("assistant", "true")]` in two modules and a host that chooses `Tag("assistant")`,

- When an MCP client lists the tools, then it gets those operations and no other.

## Requirements

- FR-001: The MCP server MUST list and run only the operations the host's tool selection chooses.
- FR-002: A tool selection MUST choose the operations of the modules it names, the operations with a client tag key it
  names and the operations it names, and MUST leave out the operations it excludes, whatever chose them.
- FR-003: A tool selection MUST choose only among the operations whose transports include the surface it serves.
- FR-004: Agents and MCP MUST use one tool selection type with one rule.
- FR-005: The host MUST fail to start when it references `Elarion.AspNetCore.Mcp`, a composed module has an operation
  that may be on MCP, and the host's selection chooses nothing; the message MUST name `UseMcp`.
- FR-006: `AddElarionMcp`, for a host composed by hand, MUST refuse a selection that chooses nothing.
- FR-007: The host MUST fail to start when a tool selection, of MCP or of an agent, names a module, a client tag key or
  an operation that no composed module declares.
- FR-008: A module switched off by configuration MUST count as declared for FR-007.
- FR-009: The host MUST fail to start when a tool selection chooses by name an operation whose transports exclude the
  surface it serves.
- FR-010: The default of `Transports` MUST stay `All`, and `HandlerTransports.Mcp` MUST keep its value.

## Success criteria

- SC-001: An operation added to a composed module is not an MCP tool until the host names it, its module or its tag.
- SC-002: A host that served MCP before the change serves the same tools after one `UseMcp` call, which the start's
  message names.

## Out of scope

- A way to choose every operation at once.
- A tool selection in configuration.
- Renaming `[Handler]`, `HandlerTransports` or `[McpHandler]`: that is
  [ADR-0218](../docs/decisions/0218-the-handler-attribute-becomes-operation.md).
- Tools per user or per client: authorization decides what a caller may run, on MCP as on every transport.
- MCP resources and prompts.

## Decisions

- [ADR-0234](../docs/decisions/0234-mcp-serves-the-operations-the-host-chooses.md): MCP serves the operations the host
  chooses (this spec).
- [ADR-0207](../docs/decisions/0207-an-agent-runs-the-application-s-operations-for-the-signed-in-user.md): an agent's
  tool selection (amended).
- [ADR-0152](../docs/decisions/0152-one-composition-entry-and-generation-on-reference.md): referencing a package
  registers it.
