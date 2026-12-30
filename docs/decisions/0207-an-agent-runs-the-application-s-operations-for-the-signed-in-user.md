---
type: Architecture Decision Record
title: "ADR-0207: An agent runs the application's operations for the signed-in user"
description: "An agent is a conversation with a model endpoint whose tools are the application's own operations, run with the signed-in user's rights: HandlerTransports.Agent, a per-agent tool catalogue, approvals in Elarion, sessions owned by their user in an IAgentSessionStore, and the Copilot runtime behind an IAgentRuntime seam in Elarion.Agents.Copilot."
status: draft
---
# ADR-0207: An agent runs the application's operations for the signed-in user

- Status: Proposed
- Date: 2026-12-13
- Amended by: [ADR-0211](0211-the-agent-turn-speaks-ag-ui.md) (the turn speaks AG-UI: the streamed turn, the
  approval answer and an expired approval are decided there)
- Related: [ADR-0017](0017-dependency-light-core.md), [ADR-0034](0034-abstractions-holds-contracts-not-implementations.md),
  [ADR-0152](0152-one-composition-entry-and-generation-on-reference.md), [ADR-0045](0045-handler-action-audit-trail.md),
  [spec 0058](../../specs/0058-agents.md)

## Context

An application wants an assistant that acts for the person signed in: it reads and changes the application's data by
calling the application's own operations, with that person's rights, and it may call tools of a remote MCP server. The
conversation runs against a model endpoint the application configures (the Anthropic Messages API, or an endpoint that
speaks it). Writing the agent loop (tool calls, streaming, compaction, retries, session state) is a project of its own;
`Microsoft.Copilot.SDK` 2.0.12 ships one, a runtime the application spawns, that can be told to use only a named model
endpoint and only the tools the application supplies (`CopilotClientMode.Empty`).

A spike settled what the runtime does: which requests reach the endpoint and with which headers, how a tool call, an
approval, an abort and a crash look, where session state is written, and what a resume needs. The findings and their
evidence are in the spike report on the `spike/agents-copilot` branch (`spikes/agents-copilot/README.md`); this record
takes them as given. Ten choices followed from them.

## Decision

1. **Operations become agent-callable through a transport flag and a catalogue.** `HandlerTransports.Agent = 8` is a
   new flag, included in `All`, so a handler opts out of agents as it opts out of MCP
   (`Transports = HandlerTransports.All & ~HandlerTransports.Agent`). The flag says whether an operation *may* be an
   agent's tool; which operations an agent *gets* is its tool selection, by module, tag and name. An agent with no
   selection gets no operation. The generated tool metadata table covers operations on MCP or on agents, and each
   entry carries its transports, so the MCP server keeps listing only its own.
2. **The tool invoker and the input schema are reused where they are.** An agent's tool call goes through
   `RpcToolInvoker` and its input schema is `RpcMcpInputSchema.Build`, reflected at run time with the same DataAnnotations
   keywords as MCP's. `RpcToolInvoker` gains an options bag (`RpcToolCallOptions`) with an explicit idempotency key, so
   the runtime's tool-call id seeds `[Idempotent]` operations, and the telemetry system name, so agent calls are not
   counted as MCP. A transport-neutral name for the two types is a follow-up. (Amended by
   [ADR-0208](0208-a-tool-s-input-schema-is-built-from-the-request-s-serializer-metadata.md): the schema is built from
   the request's JSON metadata, so the agent packages are AOT-compatible; the generator emits no schema text.) An agent's
   schema leaves out the member for the answers to a decision (decision 8). MCP's keeps it, because an MCP client's caller
   may answer.
3. **The application redistributes the runtime.** `Elarion.Agents.Copilot` depends on the SDK, whose build downloads
   the runtime (a proprietary bundle under the GitHub Copilot CLI License, 427 to 437 MB per RID in the output) from
   GitHub at build time. The package puts the bundle's `LICENSE.md`, which the SDK's own targets leave out, back next
   to the runtime in build and publish output. An opt-in property, `ElarionAgentsSpawnedOnly`, leaves out the
   in-process library (the same runtime a second time, about 195 MB) for an application that only spawns the runtime.
4. **The documented `Microsoft.Extensions.AI` pin moves to 11.0.1.** The SDK needs Abstractions 11.0.1; the MCP SDK
   `Elarion.AspNetCore.Mcp` brings builds against 10.11.0 and runs on 11.0.1.
5. **The default connection is a spawned child with a supervisor.** One client per process; sessions of every user
   share it. A lost connection fails the open turns with `TurnFailed`, starts a new client and resumes each session on
   its next turn with everything re-supplied. In-process and TCP are options.
6. **Sessions live in an `IAgentSessionStore`, owned by their user.** The contract is in `Elarion.Abstractions`; it
   holds the ownership record (session, owner, tenant, agent) and the files the runtime writes for the session, through
   the runtime's session file system. `Elarion.Agents` ships a store over a base directory, the zero-setup default for
   one node; `Elarion.Agents.PostgreSql` keeps both in the application's database, so any node resumes any session.
   Every session operation checks the owner (and the tenant) first; another user's session is not found.
7. **The system prompt is replaced.** The runtime's coding-agent prompt (8,021 characters, with the host's session
   path) never reaches the endpoint: the prompt is a short neutral base text of Elarion's followed by the agent's
   instructions. The base text is an option.
8. **Approvals are decided in Elarion, by a replaceable policy.** The runtime's own permission step is skipped for the
   application's operations; the tool function asks `IAgentApprovalPolicy`. The default: a query runs without asking;
   a command asks; a previewable command runs as a preview first and the approval carries the outcome, the commit then
   sends its fingerprint; a `[RequiresDecision]` failure is answered by the person, never by the model. An answer in the
   model's arguments is therefore dropped before the policy, the person and the operation see the call. The two preview
   members are not dropped: they only narrow a call, and without them the model's dry run would become a write under a
   policy that does not ask. A call that asks for the preview itself is answered with it, without an approval. An approval
   stays open until answered, the turn is aborted (pending approvals are dropped), or the timeout (10 minutes) answers
   that no one is available. (ADR-0211: approvals are interrupts, and an expired one cancels the turn.) A remote MCP server's tools ask through the same broker.
9. **Model limits come from configuration, then from the endpoint.** A limit configured for a model name wins;
   otherwise the endpoint's `GET /v1/models` entry, when it carries one (`context_length`, `max_input_tokens`,
   `max_output_tokens`, `max_tokens`); otherwise the runtime's defaults. The list is read at run time and cached
   briefly. The default model is `auto`, always sent qualified by the provider's name.
10. **The experimental SDK surface is accepted.** The SDK is pinned to an exact version, `MCPSDK001` is suppressed
    inside the package only, and the package follows the SDK's releases.

Two rules come with them. The model endpoint and each remote MCP server take static headers from configuration plus a
callback that receives the turn's principal and the session id, so an application adds a per-user header without
Elarion knowing its name. An operation an agent runs records the session id and the call as audit details
(`agent.session_id`, `agent.tool_call_key`): the audit scope gains *call details*, set once for a dispatch scope and
kept on every record built in it, rather than two new `AuditRecord` members and columns.

A tool-call id is opaque and can be several hundred characters long, because a model endpoint may pack state it needs
back into it. Elarion hands it back to the runtime exactly as it came. What it derives from the id, the idempotency key
and the audit detail, is a bounded *call key* instead: `agent-` and the SHA-256 of the session id and the tool-call id.
That key fits every store, and differs between two sessions that reuse an id. Rejected: the raw id as the key, which
overflows a store's key column, and a truncated id, which can collide.

The agent's own operations (`agents.sessions.create`, `agents.sessions.list`, `agents.sessions.delete`,
`agents.models.list`, `agents.approvals.answer`, and the streamed turn `RunAgentTurn`) are a module, `Agents`, in
`Elarion.Agents`: a host that references the package composes it, and its handlers run in the pipeline like any
other. The turn is an `IStreamHandler`, which the host maps over SSE. (ADR-0211 replaces the streamed turn and
`agents.approvals.answer` with one AG-UI run endpoint.)

## Consequences

- An application gets an assistant by referencing two packages and naming a model endpoint and an agent's tools. A
  handler that must never be an agent's tool says so with its transports, as for MCP.
- Every application that references `Elarion.Agents.Copilot` ships a proprietary runtime of about 430 MB per RID and
  downloads it at build time; a build without network sets the SDK's skip or mirror properties. This is documented
  where the package is chosen.
- The agent sees the application only through operations that check the signed-in user's rights. An error comes back
  to the model as JSON with an `error` member; the runtime marks no tool result as failed, so the base prompt tells the
  model to read it.
- Approvals do not depend on the runtime: a second runtime adapter gets them for free, and the tests run them
  without the runtime. The price is that the runtime's own permission prompts are unused for the application's tools.
- The packaged `Agents` module is the first module a framework package ships. Its handlers are public (a one-assembly
  module); the host maps the streamed turn itself, as for any stream handler.
- The base-directory store keeps state on one node's disk; an application that runs more than one node uses the
  PostgreSQL store. No EF-tier store is built yet.
- With more than one node, a session's turns and the answers to its approvals must reach the same node: route by session, or run agents on one node. Pending approvals, the running-turn guard and
  the runtime's open session are in the node's memory; the store only lets another node resume a session once the first
  is gone. Elarion has no cross-node signal a server-side waiter can use (each PostgreSQL package that listens runs its
  own `LISTEN` loop, and client events reach clients), and this change does not add one. Relaying an answer to the
  turn's node and a turn lease in the store are follow-ups (spec 0058's plan); with them the limit would shrink to the
  open runtime session, which a lease's generation would also settle.
- Tests that need the runtime are skipped when it is absent, so a build without network still passes.

## Rejected alternatives

- **Reuse `HandlerTransports.Mcp`** for agents: an application that publishes an MCP server and runs an assistant
  wants different sets, and an MCP client is a different caller from the signed-in user's assistant.
- **The catalogue alone, no flag**: a handler could not refuse agents once and for all; a catalogue that selects a
  whole module would pick it up.
- **Rename the invoker and the schema builder now** to a transport-neutral name: right, but a rename of a public type
  belongs in its own change. **Compile-time schemas now**: the generator does not describe DataAnnotations keywords
  yet; MCP has the same limit.
- **Build on Microsoft Agent Framework.** Its Copilot provider (`Microsoft.Agents.AI.GitHub.Copilot`, prerelease,
  `AsAIAgent()` on a `CopilotClient`) wraps the same runtime in a generic agent abstraction, while what this design
  needs is configured on the Copilot session itself (provider and per-session headers, the replaced prompt, the tool
  allow-list, the session file system, the MCP permission handler, resume); it adds a layer without removing the
  dependency, and it pairs with another SDK package line than the one pinned here (not verified). Its own loop
  (`ChatClientAgent` over an `IChatClient`) would drop the proprietary runtime, but Elarion would then own an agent
  loop (compaction, retries, session persistence), and the point of this design is to own none and maintain none. The
  shared abstraction both build on, `Microsoft.Extensions.AI`, is used already: the adapter hands each operation to
  the runtime as an `AIFunction`. `IAgentRuntime` is SDK-free, so another runtime adapter can still be added later
  without changing the catalogue, the invoker, approvals, ownership or the operations.
- **Approvals through the runtime's permission handler**: it works (the spike verified it), but ties the policy to one
  runtime and its experimental `PermissionDecision`, and cannot run a preview before asking.
- **In-process connection by default**: the SDK's own default, but a crash of the runtime takes the application down;
  the spawned child dies alone and the supervisor recovers.
- **Session state in the runtime's base directory only**: no node but the one that wrote it can resume a session, and
  nothing checks the owner. **An EF-tier store now**: no application asked for it; the SQL tier serves both hosts.
- **Keep the runtime's system prompt and append**: it describes a coding agent working in a repository and leaks the
  host's path; an application's assistant is neither.
- **Hard-code model limits** or read them only from configuration: an endpoint that publishes its limits would be
  ignored, and a new model would need a release.
- **New `AuditRecord` members** for the session and the tool call: a schema change in both audit stores for two values
  that `Details` already carries, and that only agent calls have.
- **Remove the duplicate runtime file by default**: it changes the layout the SDK's in-process connection expects.
