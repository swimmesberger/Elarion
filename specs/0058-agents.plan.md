---
type: Plan
title: "Plan for spec 0058: agents that run the application's operations for the signed-in user"
description: "How agents are built: HandlerTransports.Agent and the tool metadata in the generator, the session store contract in Abstractions, the SDK-free Elarion.Agents (definitions, catalogue, invoker, approvals, the Agents module, the base-directory store), the Copilot runtime adapter, the PostgreSQL store, and where the tests sit."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-13T16:00:00Z }
status: draft
---
# Plan for spec 0058: agents that run the application's operations for the signed-in user

Builds [spec 0058](0058-agents.md) as decided in
[ADR-0207](../docs/decisions/0207-an-agent-runs-the-application-s-operations-for-the-signed-in-user.md).

## Packages and types

- **`Elarion.Abstractions`**
  - `HandlerTransports.Agent = 8`; `All` becomes `Rpc | Mcp | Connection | Agent` (FR-001).
  - `Elarion.Abstractions.Agents`: `IAgentSessionStore` (sessions and their files), `AgentSession` (id, owner, tenant,
    agent, title, created), `AgentSessionFile` (path, directory or file, length, modified, content when read).
- **`Elarion.Generators`**: the model reads the `Agent` flag (default when absent: all four); the transports
  expression names it; the manifest encodes it as one more field (an older manifest decodes without it as off). The
  tool metadata table (`RpcMcpMethodMetadata[]`) covers entries on MCP or on agents and carries `Transports`.
- **`Elarion.JsonRpc`**: `RpcMcpMethodMetadata.Transports` (default `Mcp`); `RpcToolCallOptions` (context, idempotency
  key, telemetry system) and an `RpcToolInvoker.InvokeAsync` overload taking it (FR-005). The idempotency key from the
  options wins over `_meta`.
- **`Elarion.AspNetCore.Mcp`**: lists only metadata entries whose `Transports` include `Mcp`.
- **`Elarion` core, `Auditing/AuditScope`**: `SetCallDetail(name, value)`, details kept for the scope and copied into
  every record it builds (FR-006).
- **`Elarion.Agents`** (depends on `Elarion` and `Elarion.JsonRpc`; runs the Elarion generator on itself):
  - Options and definitions: `AgentsOptions` (model endpoint, MCP servers, models and their limits, approval timeout,
    base prompt, model-list cache), `ModelEndpointOptions`, `RemoteMcpServerOptions`, `AgentHeaderContext` and the
    header callbacks (FR-015), `AgentDefinition` and `AgentDefinitionBuilder` (instructions, tool selection by module,
    tag and name with exclusions, MCP tools, skill folders, model) (FR-002, FR-016, FR-017).
  - `UseAgents(…)` on `IElarionBuilder`; `AgentsPackageDefaults` registers the services when the package is referenced.
  - `AgentToolCatalog`: the tools of an agent from `HandlerDispatcher.RoutesFor(Agent)`, the route's client metadata
    (module, tags), `IRpcMcpMetadataSource` (description, parameter descriptions) and `RpcMcpInputSchema`.
  - `AgentToolInvoker`: the call through `RpcToolInvoker` with the principal, the session id and tool-call id in a
    `DispatchScopeContext`, and the error JSON (FR-003, FR-004); `AgentCallScopeInitializer` sets the audit call details.
  - `IAgentApprovalPolicy` / `DefaultAgentApprovalPolicy`, `AgentApprovalMode`; `AgentApprovalBroker` (pending
    approvals per session and tool call, timeout, drop on abort) (FR-007, FR-008).
  - `IAgentRuntime` and `AgentTurn` (the seam a runtime adapter implements; the turn carries the definition, the tools,
    the prompt, the resolved model, headers and MCP servers, a sink for items, and the tool callback that applies the
    approval policy) (FR-011, FR-012).
  - `AgentTurnItem` and its cases, the streamed wire contract.
  - `AgentSessions`: create, list, delete, run a turn, answer an approval; every call checks owner and tenant (FR-010).
  - `AgentModelCatalog`: the endpoint's `GET /v1/models`, cached, and limit resolution (FR-019).
  - `AgentPrompt.DefaultBaseText` (FR-018).
  - `FileSystemAgentSessionStore`, the default store over a base directory.
  - The `Agents` module: `agents.sessions.create`, `agents.sessions.list`, `agents.sessions.delete`,
    `agents.models.list`, `agents.approvals.answer` on the operation wire and over connections, and the stream
    handler `RunAgentTurn`, which the host maps over SSE (`ElarionHttpResults.ToStreamResult`). It is the first module
    a framework package ships: a test host composes only the modules it declares (the tests filter packaged modules
    out of their metadata references).
- **`Elarion.Agents.Copilot`** (the only package that references `Microsoft.Copilot.SDK`): `CopilotAgentRuntime`
  (one client, sessions created or resumed with everything re-supplied, events mapped to items, abort on a consumer
  that goes away, the supervisor that replaces a lost client) (FR-013, FR-014). Operations are tools whose function
  applies the approval policy itself, so the runtime's own permission step approves them; it asks only for a remote
  MCP server's tool, and that question goes through the same broker. `AgentSessionFsProvider` over
  `IAgentSessionStore`; `CopilotAgentOptions` (connection, runtime path, base directory); `buildTransitive` targets
  for the licence and `ElarionAgentsSpawnedOnly` (FR-020); package defaults.
- **`Elarion.Agents.PostgreSql`**: `PostgreSqlAgentSessionStore` over two tables in the application's schema, beside
  the other SQL-tier stores, written on a session of its own per call on the catalog database (on a store per tenant
  the sessions live in the catalog, the tenant in their ownership record); its migration stream `Elarion.Agents`;
  package defaults that replace the file-system store when the host names PostgreSQL.

## Data

A session is a row (id, owner, tenant, agent, title, created) plus the runtime's files for it, keyed by session and
relative path. The runtime writes `events.jsonl` (appended per event), `workspace.yaml` and checkpoints; nothing in
them is a credential (the spike checked). The file-system store keeps `<SessionDirectory>/<id>/session.json` and
`<SessionDirectory>/<id>/files/<path>`; the PostgreSQL store keeps `elarion_agent_sessions` and
`elarion_agent_session_files`, a directory a row of its own and each row with its parent's path, the files going with
their session (`ON DELETE CASCADE`).

## Follow-ups

More than one node (found in review; the limit is documented on the agents page and in ADR-0207):

- **Relay an approval's answer to the turn's node.** The broker records a pending approval in the store (session, call
  key, node); `agents.approvals.answer` on another node writes the answer and signals the turn's node, which completes
  its waiter. PostgreSQL: a row plus `NOTIFY` on a channel of the package, with a poll as the fallback after a lost
  `LISTEN` connection. Needs a cross-node signal Elarion lacks for server-side waiters: share one `LISTEN` loop in
  `Elarion.Sql.PostgreSql` rather than add a third copy.
- **A turn lease in the store.** `IAgentSessionStore` gains a per-session turn lease (holder, expiry, generation): taken
  when a turn starts, renewed while it runs (a turn may wait ten minutes for an approval), released at its end, expired
  after a crash. A second node is refused with `agents.turn_running`. The file-system store keeps it in process.
- **A stale open session.** The runtime compares the lease's generation with the one its open session last saw, and
  resumes from the store when another node ran a turn in between.

## Tests

In `Elarion.Tests`, folder `Agents/`:

- Without the runtime: the catalogue (selection, opt-out, no selection), the invoker (permitted, forbidden,
  validation, per-turn caller, idempotency key, audit details), the approval broker and policy (allow, deny, timeout,
  abort, preview first, decision), ownership through `AgentSessions` with a scripted `IAgentRuntime`, the
  file-system store, the model catalogue against the fake endpoint, the MCP server listing only MCP entries.
- With the runtime (skipped when no runtime is found): against the fake model endpoint and fake MCP server ported from
  the spike, the scenarios of the spike: tool calls as the turn's user, approvals, streaming and usage, crash and
  resume, two users on one runtime, resume from the store on a fresh client, MCP tool selection and headers, skills.
- The PostgreSQL store: Testcontainers, skipped without Docker.
- Two nodes over one store, over shared files and over PostgreSQL: the answer on the wrong node is refused with a
  message that says so, and the second node does not see the running turn (the documented limit, pinned so the
  follow-ups flip it).

The test project sets `CopilotSkipCliDownload=true` unless `ElarionAgentsRuntimeTests=true`, so a build without
network passes; the runtime tests find the runtime through `COPILOT_CLI_PATH` or the output's `runtimes` folder.
