---
type: Architecture Decision Record
title: "ADR-0234: MCP serves the operations the host chooses"
description: "The MCP server lists and runs only the operations the host's tool selection chooses, by module, client tag and name minus exclusions, the same selection an agent has; HandlerTransports.Mcp says only that an operation may be a tool, a host that serves MCP without a selection fails its start, and a selection that names what the composition does not declare fails it too."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-17T23:55:00Z }
status: stable
---
# ADR-0234: MCP serves the operations the host chooses

- Status: Accepted
- Date: 2026-12-17
- Amends: [ADR-0207](0207-an-agent-runs-the-application-s-operations-for-the-signed-in-user.md) (the agent's tool
  selection becomes the shared tool selection, and its names are checked)
- Related: [ADR-0152](0152-one-composition-entry-and-generation-on-reference.md) (referencing the package registers the
  server), [ADR-0218](0218-the-handler-attribute-becomes-operation.md) (proposes `[Operation]` and `[McpTool]`),
  [spec 0077](../../specs/0077-mcp-tool-selection.md)

## Context

An operation is on MCP when its `Transports` include `HandlerTransports.Mcp`, and `Transports` defaults to `All`. A host
that references `Elarion.AspNetCore.Mcp` therefore serves every operation of every composed module as an MCP tool,
including the ones a developer wrote for the UI and never thought of as tools. A new module, or a packaged module
updated to a new version, adds tools without a line changing in the host. Authorization still applies on MCP, so this
is no hole in the rights; it is an exposure nobody chose: an MCP client is a model acting for a person, and the tools it
sees shape what it does.

Agents already separate the two questions (ADR-0207). `HandlerTransports.Agent` says that an operation *may* be an agent
tool; the agent's tool selection, by module, client tag and name minus exclusions, says which operations *are*, and an
agent without a selection gets none. MCP has only the first question.

The flag cannot carry the second one. It is written by the module's author, and for a packaged module the author does
not know the application: whether its operations are tools is the application's decision. A default of `Transports`
without MCP would move the decision to every handler and still leave it with the author.

## Decision

1. **One tool selection for agents and MCP.** `ToolSelection` in `Elarion.JsonRpc`, beside the tool metadata both read,
   replaces `AgentToolSelection`. It chooses the operations of modules, the operations with a client tag
   (`[ClientTag]`) and operations by name, and leaves out the operations it excludes, whatever chose them. It chooses
   only among the operations whose transports include the surface it serves.
2. **The MCP server serves its selection.** The host chooses in `UseMcp`, with the agent's vocabulary:

   ```csharp
   builder.AddElarion(elarion => elarion.UseMcp(mcp => mcp
       .Module("Billing")                 // every operation of the module that may be on MCP
       .Tag("assistant")                  // every operation with the client tag
       .Operations("clients.search")      // single operations
       .Except("invoices.purge")));       // never, whatever chose it
   ```

   An operation the selection does not choose is neither listed nor callable on MCP. `HandlerTransports.Mcp` keeps its
   value and means that an operation may be a tool: a module withholds an operation from MCP by leaving it out of
   `Transports`, and no selection brings it back. The default of `Transports` stays `All`.
3. **A host that serves MCP without a selection fails its start.** When a composed module has an operation that may be
   on MCP and the host chooses none, the start check names `UseMcp` and the methods that choose. A host that does not
   want MCP does not reference the package. There is no way to choose everything: a host lists its modules, so a module
   added later is on MCP only when the host says so.
4. **A selection names what the composition declares.** A module, client tag or operation that no composed module
   declares fails the start, for MCP and for agents. A module switched off by configuration still counts as declared,
   so configuration does not break a selection. An operation chosen by name whose transports exclude the surface fails
   the start too, since the host asks for what the module withholds. A misspelled name in `Except` would otherwise leave
   on MCP the operation it was meant to keep off.
5. **It ships as a breaking change of its own.** It does not depend on ADR-0218, which renames the attribute and
   `[McpHandler]` and leaves the flag's meaning to this decision.

## Consequences

- What an MCP client sees is written in the host, in one place, and reviewed with it. A new module or a new version of a
  packaged module adds no tool by itself.
- **Every host that serves MCP fails its start after the upgrade** until it chooses, with a message that says how. The
  fix is one `UseMcp` call that names the modules it served before.
- A host that wants an operation on the operation wire and not on MCP no longer edits the handler: it leaves it out of
  the selection. `Transports` stays for what a module never offers.
- The agent's selection checks its names, so an agent whose selection names a module the host does not compose now fails
  the start instead of running with fewer tools.
- The generated tool metadata carries each operation's module and client tags, and the generator emits the names the
  composition declares, switched off or not, so the start check can tell a misspelling from a module switched off.

## Rejected alternatives

- **A host switch that limits MCP to operations that name it explicitly.** The generator would have to tell an omitted
  `Transports` from `Transports = All`, and the same handler would mean different things in two hosts. A packaged
  module's author would still decide.
- **A default of `Transports` without MCP**, or a required `[McpTool]` per handler. The decision stays with the author
  of each handler, a packaged module's author included, and an application that wants a module's operations on MCP
  edits every handler or cannot.
- **An empty server without a selection.** The host references the package and serves `/mcp` with no tool, and its
  developer has to find out why. A start that fails with the fix in its message costs a minute once.
- **A way to choose everything** (`mcp.All()`). It is the old default in one call, and a module added later would join
  silently.
- **A selection of its own for MCP.** Two vocabularies for one decision, and a fix to one that the other misses.
- **The selection in configuration.** Which operations a model may call is reviewed with the code, like an
  authorization policy; configuration can still switch a module off.
