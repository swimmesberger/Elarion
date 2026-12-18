---
type: Plan
title: "Plan for spec 0077: MCP serves the operations the host chooses"
description: "How the tool selection becomes shared: ToolSelection and the declared names in Elarion.JsonRpc, module and tags on the tool metadata, the generator's declarations, the MCP options and start checks, the agents' switch to the shared type, and where the tests sit."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-17T23:59:00Z }
status: draft
---
# Plan for spec 0077: MCP serves the operations the host chooses

Builds [spec 0077](0077-mcp-tool-selection.md) as decided in
[ADR-0234](../docs/decisions/0234-mcp-serves-the-operations-the-host-chooses.md).

## The shared selection (`Elarion.JsonRpc`, namespace `Elarion.JsonRpc.Mcp`)

Both consumers already reference `Elarion.JsonRpc` for the tool metadata, so the selection lives beside it.

- `ToolSelection`, a record with `Modules`, `Tags`, `Operations`, `Excluded` and `IsEmpty`, moved from
  `Elarion.Agents.AgentToolSelection` (FR-004). `Chooses(operation, module, tags)` holds the one rule: excluded loses,
  then a name, a module or a tag key chooses (FR-002). Names compare ordinally, like the agents' rule today.
- `ToolDeclarations`: the module names the composition declares and every operation it declares, with its module, its
  transports and its client tag keys, switched off or not. `ToolSelection.Check(declarations, surface, owner)` returns
  the first problem as a message: a module, tag or operation that is not declared (FR-007), or an operation chosen by
  name whose transports exclude the surface (FR-009). The surface's flag filters the candidates at choosing time
  (FR-003).
- `RpcMcpMethodMetadata` gains `Module` and `Tags` (the client tag keys), so the MCP server can choose from the table
  before the container exists. `IRpcMcpMetadataSource` gains `Declarations`; `RpcMcpMetadataSource` takes them, and
  derives them from its methods when a hand-composed host passes none.

## The generator

- `McpMetadataEmission.AppendElements` writes `Module` (null for operations under no module) and `Tags`.
- A new `GetToolDeclarations()` in the bootstrapper lists every composed module and every operation of every module,
  unconditionally, so a module switched off by configuration still counts as declared (FR-008). `GetMcpMetadata`
  passes it to the source.
- The tool table and its registration are emitted whenever the host references `Elarion.JsonRpc`, no longer only when
  an operation may be a tool, so the agents' check always has the declarations. A table without MCP entries registers
  no MCP server, as before.

## The MCP package

- `ElarionMcpOptions.Tools` (a `ToolSelection`) and the fluent `Module`, `Tag`, `Operations` and `Except`, which add to
  it, so `UseMcp(mcp => mcp.Module("Billing"))` reads like the agent's builder. `McpPackageDefaults` copies it.
- `McpMethods(metadata, selection)` keeps the entries on MCP that the selection chooses; registration and `BuildTools`
  use it, so a tool not chosen is neither listed nor callable (FR-001).
- `AddElarionMcp` throws for an empty selection, as it does for a missing server name (FR-006).
- `McpPackageDefaults.Register`, when the table has an operation that may be on MCP: an empty selection or a failed
  `Check` registers a start check with the message and no server, so `AddElarion` itself does not throw (FR-005,
  FR-007, FR-009); otherwise it registers the server as today.

## The agents

- `AgentDefinition.Tools` becomes a `ToolSelection`; `AgentDefinitionBuilder` keeps its methods. `AgentToolCatalog`
  calls `ToolSelection.Chooses`.
- `AgentsStartCheck` checks each agent's selection against the declarations of the registered tool table (FR-007,
  FR-009). A hand-composed host without a table has nothing to check against and is not checked.

## Hosts that serve MCP

The samples Billing and Notebook choose their modules with `UseMcp`; the project templates and the `elarion` skill are
checked for MCP hosts and examples.

## Tests

- `ToolSelectionTests` (`tests/Elarion.Tests/JsonRpc`): the rule and every message of `Check`.
- `ModuleBootstrapperTransportTests`: `Module` and `Tags` in the table, `GetToolDeclarations` with a switchable module
  and an operation that is on no tool surface.
- `ElarionMcpTests`: `BuildTools` lists the chosen operations only; `AddElarionMcp` refuses an empty selection.
- `ElarionMcpEndToEndTests`: a client lists the chosen tool, and calling a tool that is not chosen answers an unknown
  tool and runs no handler.
- A compiled host (`CompiledWebApplication`) with two modules: the start fails without a selection, with a misspelled
  `Except`, and with an operation chosen by name that withholds MCP; it starts with a module switched off; the tools
  of a `Tag` selection.
- The agents' tests move to `ToolSelection`; a misspelled module in an agent's selection fails the start.
