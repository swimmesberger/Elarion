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
    approvals per session and tool call, deadline, drop on abort) (FR-007, FR-008). Each pending entry is an
    interrupt the turn has opened: an approval, a decision or a question (FR-009, FR-027).
  - `IAgentRuntime` and `AgentTurn` (the seam a runtime adapter implements; the turn carries the definition, the tools,
    the prompt, the resolved model, headers and MCP servers, a sink for items, and the tool callback that applies the
    approval policy) (FR-011, FR-012).
  - `AgentTurnItem` and its cases: the seam between a runtime adapter and `Elarion.Agents`, no longer a wire contract
    (no JSON polymorphism). `AgentToolCallsRequested` lists the calls of one model message (FR-022);
    `AgentToolCallFinished` carries the content the model received; `AgentQuestionAsked` is a question.
  - `AgentRunEvents`: turn items to AG-UI events (`AGUI.Abstractions`), the only place that knows both (FR-011).
  - `AgentRuns` (singleton, hosted): parked turns per session and user, the bound, the reaper at the interrupts'
    deadline, cancellation on shutdown (FR-028); the run's state machine for a new message and for a resume
    (FR-024, FR-025, FR-026).
  - `AgentTranscript`: AG-UI messages appended to `elarion/transcript.jsonl` among the session's files as a run streams, read
    back with the open interrupts by `agents.sessions.get` (FR-029).
  - Access mode (ADR-0212): `AgentAccessMode` and `AgentSession.AccessMode` in `Elarion.Abstractions.Agents`,
    `IAgentSessionStore.SetAccessModeAsync`; `AgentDefinition.MaxAccessMode`, `InitialAccessMode` and
    `ReadOnlyMcpTools` (builder `AccessMode`, `ReadOnlyMcpTools`); `AgentSessions.SetAccessModeAsync` behind
    `agents.sessions.setAccessMode`; `AgentTurnHost` reads the mode from the store before a command's preview and
    approval, after the approval and before a decided call runs again, and in `ApproveMcpCallAsync` with the
    runtime's `readOnlyHint` (FR-031 to FR-036); `PrepareAsync` offers a read-only turn only queries (FR-034).
  - `AgentSessions`: create, list, get, delete, run; every call checks owner and tenant (FR-010).
  - `AgentModelCatalog`: the endpoint's `GET /v1/models`, cached, and limit resolution (FR-019).
  - `AgentPrompt.DefaultBaseText` (FR-018).
  - `FileSystemAgentSessionStore`, the default store over a base directory.
  - The `Agents` module: `agents.sessions.create`, `agents.sessions.list`, `agents.sessions.delete`,
    `agents.sessions.get`, `agents.models.list` on the operation wire and over connections, and the stream handler
    `RunAgent` (AG-UI `RunAgentInput` in, events out), which the host maps over SSE
    (`ElarionHttpResults.ToStreamResult` with `SseKeepAlive.Comment`, FR-030). It is the first module
    a framework package ships: a test host composes only the modules it declares (the tests filter packaged modules
    out of their metadata references).
- **`Elarion.Agents.Copilot`** (the only package that references `Microsoft.Copilot.SDK`): `CopilotAgentRuntime`
  (one client, sessions created or resumed with everything re-supplied, events mapped to items, abort on a consumer
  that goes away, the supervisor that replaces a lost client) (FR-013, FR-014). Operations are tools whose function
  applies the approval policy itself, so the runtime's own permission step approves them; it asks only for a remote
  MCP server's tool, and that question goes through the same broker. The assistant message's tool requests become
  `AgentToolCallsRequested`; the runtime's `ask_user` and elicitation handlers become questions when the agent allows
  them (FR-027). `AgentSessionFsProvider` over
  `IAgentSessionStore`; `CopilotAgentOptions` (connection, runtime path, base directory); `buildTransitive` targets
  for the licence and `ElarionAgentsSpawnedOnly` (FR-020); package defaults.
- **`Elarion.Agents.PostgreSql`**: `PostgreSqlAgentSessionStore` over two tables in the application's schema, beside
  the other SQL-tier stores, written on a session of its own per call on the catalog database (on a store per tenant
  the sessions live in the catalog, the tenant in their ownership record); its migration stream `Elarion.Agents`;
  package defaults that replace the file-system store when the host names PostgreSQL.

- **`Elarion.AspNetCore`**: `SseKeepAlive { Event, Comment }` and a `ToStreamResult` overload taking it; the comment
  style frames each item as `data:` and writes `: keep-alive` itself, since `SseFormatter` writes no comment.

## Data

A session is a row (id, owner, tenant, agent, title, created, access mode) plus the runtime's files for it, keyed by session and
relative path. Elarion writes `elarion/transcript.jsonl` (one AG-UI message per line, appended) beside them, outside the roots the runtime addresses. The runtime
writes `events.jsonl` (appended per event), `workspace.yaml` and checkpoints; nothing in
them is a credential (the spike checked). The file-system store keeps `<SessionDirectory>/<id>/session.json` and
`<SessionDirectory>/<id>/files/<path>`; the PostgreSQL store keeps `elarion_agent_sessions` and
`elarion_agent_session_files`, a directory a row of its own and each row with its parent's path, the files going with
their session (`ON DELETE CASCADE`). The access mode is the column `access_mode` (`readOnly`, `readWrite`), added by
version 2 of the `Elarion.Agents` stream with `readOnly` for the sessions that exist.

## Follow-ups

- **A third access level, writing without asking** (ADR-0212). The levels are ordered for it; the approval policy would
  read the mode.
- **Filter remote MCP tools by their hint before the model sees them.** The runtime reports `readOnlyHint` only on a
  call's permission request; offering a read-only session only hinted tools needs the tool list with annotations
  before the session opens.

More than one node (found in review; the limit is documented on the agents page and in ADR-0207):

- **Relay a resume to the parked turn's node.** The broker records an open interrupt in the store (session, call
  key, node); a resume on another node writes the answer and signals the turn's node, which completes its waiter and
  streams the run's events back. PostgreSQL: a row plus `NOTIFY` on a channel of the package, with a poll as the fallback after a lost
  `LISTEN` connection. Needs a cross-node signal Elarion lacks for server-side waiters: share one `LISTEN` loop in
  `Elarion.Sql.PostgreSql` rather than add a third copy.
- **A turn lease in the store.** `IAgentSessionStore` gains a per-session turn lease (holder, expiry, generation): taken
  when a turn starts, renewed while it runs (a turn may wait ten minutes for an approval), released at its end, expired
  after a crash. A second node is refused with `agents.turn_running`. The file-system store keeps it in process.
- **A stale open session.** The runtime compares the lease's generation with the one its open session last saw, and
  resumes from the store when another node ran a turn in between.

Other follow-ups:

- **Approve with edits.** An approval resume's `editedArgs`, validated, run through the policy and previewed again
  before the call; refused today (FR-026).
- **Titles for decision options.** `[RequiresDecision]` declares wire names only; a title per option would let the
  interrupt's schema carry `oneOf` with titles.

## Tests

In `Elarion.Tests`, folder `Agents/`:

- Without the runtime: the catalogue (selection, opt-out, no selection), the invoker (permitted, forbidden,
  validation, per-turn caller, idempotency key, audit details), the approval broker and policy (allow, deny, timeout,
  abort, preview first, decision), ownership through `AgentSessions` with a scripted `IAgentRuntime`, the
  file-system store, the model catalogue against the fake endpoint, the MCP server listing only MCP entries.
- With the runtime (skipped when no runtime is found): against the fake model endpoint and fake MCP server ported from
  the spike, the scenarios of the spike: tool calls as the turn's user, approvals, streaming and usage, crash and
  resume, two users on one runtime, resume from the store on a fresh client, MCP tool selection and headers, skills.
- The run endpoint (`AgentRunTests`): the AG-UI events of a text turn, forged messages and client tools without
  effect, another user's thread refused before the stream, approvals approved and declined, an incomplete resume, a new
  message while interrupts are open, `editedArgs` refused, decisions, questions, expiry cancelling the turn and the
  next run working, the bound per user, shutdown, reload with open interrupts, and the comment keep-alive.
- Interop (`AgentRunInteropTests`): the official `AGUI.Client` (a test-only package) drives a loopback Kestrel host
  that maps the run endpoint as the agents page does: a text turn, an approval approved, one declined, a decision and a
  question; raw requests check another user's thread and a malformed body before the stream, and the comment
  keep-alive.
- Access mode (`AgentAccessModeTests`): the starting mode and the read-only default, the ceiling, another user's
  change refused, a command refused in read-only and run after approval in read/write, a switch to read-only while an
  approval or a decision waits, a withheld command running after a switch to read/write, and remote tools by hint and
  by listing. With the runtime: a read-only session's model request carries only queries, and the runtime's
  `readOnlyHint` lets one remote tool run while the other is refused.
- The PostgreSQL store: Testcontainers, skipped without Docker.
- Two nodes over one store, over shared files and over PostgreSQL: the answer on the wrong node is refused with a
  message that says so, and the second node does not see the running turn (the documented limit, pinned so the
  follow-ups flip it).

The test project sets `CopilotSkipCliDownload=true` unless `ElarionAgentsRuntimeTests=true`, so a build without
network passes; the runtime tests find the runtime through `COPILOT_CLI_PATH` or the output's `runtimes` folder.
