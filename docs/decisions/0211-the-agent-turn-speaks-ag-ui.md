---
type: Architecture Decision Record
title: "ADR-0211: The agent turn speaks AG-UI"
description: "An agent session's runs speak AG-UI 1.0 on one run endpoint, in place of Elarion's own turn items: approvals, decisions and questions are interrupts answered by a resume, a turn that waits on the user is parked between runs and owned by `AgentRuns`, the server owns the conversation, and Elarion keeps the transcript a reloaded page reads."
status: draft
---
# ADR-0211: The agent turn speaks AG-UI

- Status: Proposed
- Date: 2026-12-14
- Amends: [ADR-0207](0207-an-agent-runs-the-application-s-operations-for-the-signed-in-user.md) (the streamed turn and
  `agents.approvals.answer`)
- Related: [spec 0058](../../specs/0058-agents.md), [ADR-0017](0017-dependency-light-core.md),
  [ADR-0052](0052-ordered-streams.md) (Elarion's SSE streams)

## Context

ADR-0207 streams a turn as Elarion's own items (`text`, `toolCallStarted`, `approvalRequested`, `decisionRequired`,
`toolCallFinished`, `usage`, `ended`, `failed`) and answers an approval through an operation of its own,
`agents.approvals.answer`, while the turn's stream stays open. It did not weigh a standard: the items are a protocol
no client speaks, so every front end writes its own reader, its own approval UI and its own recovery.

AG-UI is an open protocol between an agent backend and a user-facing application. Its 1.0 release (2026-09-17)
covers what a turn needs: runs (`RUN_STARTED`, `RUN_FINISHED`, `RUN_ERROR`), streamed text, tool calls and their
results, usage on the run's end, and, in the stable spec, interrupts with resume: a run that needs the user ends with
`RUN_FINISHED { outcome: interrupt }` carrying the open interrupts, and the next run on the thread answers them with
`RunAgentInput.resume`. Its .NET SDK (`AGUI.Abstractions`, `AGUI.Formatting`, `AGUI.Server`, `AGUI.Client`, 1.0.1,
MIT) targets net8.0 to net10.0 and is AOT-compatible. Clients exist that handle interrupts: the protocol's own
`@ag-ui/client`, assistant-ui's AG-UI runtime and CopilotKit, used as a client only.

A throwaway spike ([#298](https://github.com/swimmesberger/Elarion/pull/298), 2026-12-14, a closed pull request,
not merged) mapped every turn item, ran approvals, decisions and questions as interrupts with all three clients against one endpoint, and published with NativeAOT at zero warnings. It found
what the switch costs and what it exposes: a turn waiting on the user must outlive the HTTP request, Elarion's SSE
keep-alive breaks `@ag-ui/client`, a finished tool call carries no result for the user, and a decision's options never
reach the user.

### The ready-made path: `AGUI.Server` over `IChatClient` or the Agent Framework

`AGUI.Server` maps an `IChatClient`'s updates onto AG-UI, and Microsoft Agent Framework hosts an `AIAgent` with it
(`Microsoft.Agents.AI.Hosting.AGUI.AspNetCore`) and turns a Copilot runtime client into an `AIAgent`
(`Microsoft.Agents.AI.Copilot`). Using them would mean less mapping code of Elarion's. Read at the versions published
on 2026-12-14:

- **Approvals and questions do not become interrupts.** `AGUI.Server` turns an update's `ToolApprovalRequestContent`
  or `InterruptRequestContent` into an interrupt (`ChatResponseUpdateAGUIExtensions`). `MicrosoftCopilotAgent`
  (`Microsoft.Agents.AI.Copilot` 1.29.0-preview.261207.1) produces neither: it maps the runtime's message deltas,
  messages, tool start and end, usage, idle and error events only. The runtime's permission requests go to the
  caller's `Permissions.OnRequest` callback, and `ask_user` and elicitation to the caller's `Interaction` callbacks,
  in process, while the runtime waits. An application on that path writes the same parking of a waiting turn this
  record decides, plus an adapter from its callbacks to `AIContent`.
- **The client owns the conversation.** `MapAGUIServer` (`Microsoft.Agents.AI.Hosting.AGUI.AspNetCore`
  1.29.0-preview.261207.1) passes `RunAgentInput.messages` to the agent's run, and documents the thread id as a
  resume identifier, not an authorization boundary. Elarion's rule is the opposite: the server owns the conversation
  and the session's owner is checked before anything runs.
- **Tool calls.** Elarion's operations would be `AIFunction`s either way; the approval policy, the preview, the
  `[RequiresDecision]` hand-off and the run as the signed-in user are Elarion's, on both paths.
- **Usage** arrives on both paths.
- **Packages.** The hosting package is a preview and pulls `Microsoft.Agents.AI`, `Microsoft.Agents.AI.Hosting`,
  `AGUI.Server`, `Microsoft.Extensions.AI` (11.0.1), `Microsoft.Extensions.AI.Evaluation`,
  `Microsoft.Extensions.Compliance.Abstractions` and the configuration packages. `Microsoft.Agents.AI.Copilot` is a
  preview, its only release under that name; its predecessor `Microsoft.Agents.AI.GitHub.Copilot` (1.28.0) is built
  on `GitHub.Copilot.SDK` 1.0.14, a different package from the `Microsoft.Copilot.SDK` 2.0.12 Elarion pins. The
  preview's own floor (`Microsoft.Copilot.SDK` 2.0.3, `Microsoft.Extensions.AI.Abstractions` 11.0.1) would not move
  Elarion's pins. `Microsoft.Agents.AI.Copilot` declares `IsAotCompatible`; the hosting package does not. Not measured.

That path loses the interrupts, which are the reason to switch, and adds two preview packages and a client-owned
history. It is not less code Elarion owns.

## Decision

1. **The wire is AG-UI 1.0, and only AG-UI.** An agent session's runs speak AG-UI events. Elarion's turn items stay
   as the seam between the runtime adapter and `Elarion.Agents`, and one mapper turns them into events at the edge.
   The items lose their JSON polymorphism, so they cannot become a second wire by accident. `Elarion.Agents` depends
   on `AGUI.Abstractions` and serializes events and input with its source-generated `AGUIJsonSerializerContext`, so
   the wire is AG-UI's exactly whatever naming policy the application gives its own JSON. `AGUI.Formatting` is not
   used: its SSE writer has no keep-alive, and Elarion's stream writer does the framing. `AGUI.Server` is not used.
2. **One run endpoint.** `RunAgent`, a stream handler, takes `RunAgentInput` and streams events; the host maps it over
   SSE as it mapped the turn. The thread id is the session id. The owner check answers before any byte of the stream
   (FR-010); protocol misuse after that ends the run with `RUN_ERROR` and an `agui.*` code, other failures with the
   existing `agents.*` codes. The streamed turn `RunAgentTurn` and `agents.approvals.answer` are removed.
3. **The server owns the conversation.** Of `RunAgentInput.messages` only the newest user message is read, and only
   on a run that resumes nothing; its text is the turn's message, and a non-text content part is refused. Every
   other message, whatever its role, the client's tools, `context`, `state` and `forwardedProps` are ignored: clients
   send them on every run, and none reaches the model.
4. **Interrupts.** A turn's approvals (`tool_call`), decisions (`elarion:decision`) and questions (`input_required`)
   are interrupts. A run ends with `RUN_FINISHED { outcome: interrupt }` once each tool call of the model's message is
   finished or waits for the user. The runtime announces the message's calls (`AgentToolCallsRequested`, from the
   assistant message's tool requests), so the run ends on that signal, not on a timing window. A resume must cover
   every open interrupt, and is checked whole before anything acts; a new message while interrupts are open is refused.
   - Every interrupt carries `expiresAt`, `InterruptTimeout` (default ten minutes, which replaces `ApprovalTimeout`)
     after it opened. An approval carries the preview in its metadata. Its payload is `{approved, reason?}`; other
     members a client adds (`AGUI.Client` sends the tool call back) are ignored, and `editedArgs` is refused: edited
     arguments need validation, the policy and a fresh preview, which is a change of its own.
   - A decision's response schema lists the options `[RequiresDecision]` declares, which `AgentTool` now keeps. The
     decision waits inside the tool call, as an approval does: the model never answers it, the resume runs the
     operation as the user with the chosen option, and the model receives that run's result. A cancelled decision
     answers the model `decision.declined`.
   - Questions: the runtime's `ask_user` and elicitation handlers become `input_required` interrupts, on by default
     and switchable per agent. The form vocabulary is the runtime's, narrower than JSON Schema.
5. **A waiting turn is parked, and owned.** A run that ends on interrupts leaves its turn parked: `AgentRuns`, a
   registered service, holds it with its open interrupts. At most `MaxTurnsPerUser` (default 5) of one user's turns
   run or wait at once; a turn beyond that is refused (`agents.too_many_turns`). When the first of a parked turn's
   interrupts expires, the turn is cancelled, not continued, so no model output is produced that no client receives. Host shutdown cancels every
   parked turn. A consumer that leaves a run before it ends aborts the turn (FR-012).
6. **Elarion keeps the transcript.** As a run streams, its messages are appended to the session's transcript in the
   store, as AG-UI messages. `agents.sessions.get` answers the transcript and the open interrupts, so a reloaded page
   shows the conversation and can answer what is pending. A tool call's result is the content the model received,
   and travels on `TOOL_CALL_RESULT`.
7. **The keep-alive is a comment on this stream.** `ElarionHttpResults.ToStreamResult` takes a keep-alive style; the
   run uses `SseKeepAlive.Comment` (`: keep-alive`), which every SSE parser skips. Elarion's other streams keep their
   named keep-alive event.
8. **One node, as before.** A parked turn lives in the memory of the node that runs it, as the approval broker did; a
   resume must reach that node, and a resume elsewhere finds nothing to resume.

## Consequences

- A consumer of the old stream moves to an AG-UI client: the run endpoint replaces `RunAgentTurn` and
  `agents.approvals.answer`, approvals are answered by a resume, and `agents.sessions.get` reloads a thread.
- Any AG-UI client works without Elarion code, interrupts included.
- `Elarion.Agents` depends on `AGUI.Abstractions` 1.0.1 (and its `Microsoft.Extensions.AI.Abstractions` floor of
  10.6.0, below the 11.0.1 Elarion already resolves).
- A turn no longer holds a request open while the user decides, so a slow answer costs no connection; it costs a
  parked turn in memory, bounded per user and by its deadline.
- An expired approval no longer tells the model that nobody answered: the turn is cancelled, and the transcript
  records the open calls as not run.
- The transcript doubles what the runtime keeps of the conversation. It is what the user saw, not what the model
  reads after compaction.

## Concept map: Microsoft Agent Framework and Elarion

Elarion does not use Agent Framework, but a reader who knows it should find their way. The map was made against its
.NET source at 1.29.0 (`Microsoft.Agents.AI.Abstractions` and `Microsoft.Agents.AI`, released;
`Microsoft.Agents.AI.Copilot` and `Microsoft.Agents.AI.Hosting.AGUI.AspNetCore`, previews; commit `b9385bb` of
12 December 2026). Where the two names differ, AG-UI is the third voice: Elarion takes AG-UI's word for what is on the
wire (thread, run, interrupt) and Agent Framework's for the rest (agent, session, skill, instructions), which already
agree.

| Agent Framework | Elarion | |
| --- | --- | --- |
| `AIAgent`: an invocable object, `RunAsync` / `RunStreamingAsync(messages, session, options)` | An **agent**: a definition (`AgentsBuilder.Agent(name, …)`, `AgentDefinition`), run through a session's run (`AgentSessions.RunAsync`, the `RunAgent` stream handler) | Differs, because a turn runs as its user through the request's scope, and the agent runtime, not Elarion, runs the loop: an agent is configuration the runtime is given per turn, not an object that runs itself. |
| `AIAgent.Name`, `Description`; `ChatClientAgent` instructions | The agent's name and `Instructions(…)` | Same idea, same name. |
| `ChatClientAgent` over an `IChatClient` | The **agent runtime** (`IAgentRuntime`, `Elarion.Agents.Copilot`) and the **model endpoint** | Differs, because the runtime owns the model loop, its tools' dispatch and its history; Elarion supplies tools, prompt and model, and the runtime calls back for each tool call. |
| Tools: `AIFunction`, `AITool` | Tools: the application's operations (`AgentTool`, from `AgentToolCatalog`) and remote MCP tools | Same idea, same name; Elarion derives its tools from the operations an agent may call instead of from delegates. |
| `AgentSession`, with its `StateBag` | An **agent session**: one conversation of one user with one agent | Same idea, same name. The session holds no state bag; what the runtime keeps lives in the session store. |
| `SerializeSessionAsync` / `DeserializeSessionAsync` | None | Elarion never serializes a session object: the session is its ownership record plus the runtime's files in the store, keyed by its id, and a new runtime resumes it from the store. Agent Framework's own Copilot agent serializes only the runtime's session id (`MicrosoftCopilotAgentSession.SessionId`) for the same reason: the runtime owns the history. |
| `AgentSessionStore`, `AgentSessionStoreKey` (thread id plus partitions), the hosting packages' isolation key | `IAgentSessionStore` (files, or `Elarion.Agents.PostgreSql`) and the session's owner (tenant, user) | Same idea, different name and contents. The store keeps the owner and the runtime's own files (the SDK's session file provider writes them there), not a serialized session; a session that is not the caller's is not found, where Agent Framework partitions sessions by the caller's isolation key and creates one when none is found. |
| `ChatHistoryProvider` (`InMemoryChatHistoryProvider`, a store the application supplies) | None; the **transcript** (`elarion/transcript.jsonl`) is not one | Differs, because the runtime owns the history it sends the model (its event log, in the store) and offers no seam to supply it. Agent Framework says the same: a history provider is only relevant where the service does not keep history. The transcript is a display copy for a reload, never sent to the model. |
| `AIContextProvider`, memory, `TextSearchProvider` | None | Elarion has none: per-turn context (memories, retrieval) has no seam, only the agent's instructions and skill folders. A follow-up if an application needs it; the runtime would take it as instructions or as a tool. |
| `RunStreamingAsync` yielding `AgentResponseUpdate` (MEAI contents) | A run streams AG-UI events; inside, the runtime emits **turn items** (`AgentTurnItem`) that `AgentRunEvents` maps | Differs, because the seam carries what only Elarion knows (an approval, decision or question opened, a call's result as the model saw it), which Agent Framework would express as content types; the items are internal to the runtime seam and never a wire. |
| A run (`RunAsync`) | A **run** (AG-UI's word) | Same idea, same name. Elarion's **turn** (the work on one user message, which may span runs while it waits) has no counterpart: Agent Framework ends a run on an approval request and starts the next with the response, holding nothing in between; Elarion holds the runtime's turn, parked, because the runtime is still inside its tool call. |
| `ToolApprovalRequestContent` / `ToolApprovalResponseContent`; `ApprovalRequiredAIFunction` | An **approval** (a `tool_call` interrupt) and `IAgentApprovalPolicy` | Same idea, different name: Elarion says approval, and decides which calls need one by policy (queries run, commands ask) rather than per function. |
| `InputRequestContent` (the base of user-input requests); AG-UI's `InterruptRequestContent` | A **question** (an `input_required` interrupt) | Same idea, AG-UI's name (interrupt). |
| None | A **decision** (an `elarion:decision` interrupt, from `[RequiresDecision]`) | Elarion only: an operation that needs the user's choice. |
| Agent run middleware (`AIAgentBuilder.Use`), function-invocation middleware | The handler pipeline every tool call runs through (authorization, validation, tenancy, idempotency, audit) and the approval policy | Same idea at the tool call, different mechanism: a tool call is an operation, so the operation's pipeline is its middleware. Elarion has no run-level middleware; none is built for parity. |
| `MapAGUIServer` (`Microsoft.Agents.AI.Hosting.AGUI.AspNetCore`, over `AGUI.Server`) | `RunAgent`, mapped with `ToStreamResult(…, SseKeepAlive.Comment)` | Differs, because of the context above: the owner is checked before the stream, only the newest user message is taken, and the stream keeps alive. |
| `AgentSkill`, `AgentSkillsProvider` (a folder of `SKILL.md`) | `Skill(folder)`, served by the runtime's skill tool | Same idea, same name. |
| None | The session's **access mode** (read-only or read/write) | Elarion only; see ADR-0212. Agent Framework's nearest is per-function approval, and AG-UI's shared `state` is the client's, not an authority. |
| Background responses, `ContinuationToken` | None | Elarion has no stream resumption; a parked turn is resumed by the next run, and a run whose client leaves cancels the turn. |
| `OpenTelemetryAgent`, `LoggingAgent` | Each tool call's operation telemetry and audit record | Differs: Elarion records per operation, not per run. |

No name changed in this change for the map's sake: every difference above has its reason, and where only the name
differs (approval for tool approval, interrupt for input request) the Elarion word is AG-UI's or predates the map and
means the same.

### Open: Agent Framework's types as Elarion's contract

The map raises one question this record does not answer. Elarion could expose an `AIAgent` and an `AgentSession` of its
own, with the turn host behind them: a run yields `FunctionCallContent`, `ToolApprovalRequestContent` for approvals and
AG-UI's `InterruptRequestContent` for decisions and questions, the user comes from the request's scope as now, and the
next run carries the responses. Nothing on the list that matters seems lost on paper: `Microsoft.Agents.AI.Abstractions`
1.29.0 is released, AOT-compatible, and on `Microsoft.Extensions.AI` 11.0.1, the version the runtime's SDK pins. What
it would not bring: Agent Framework's own extension points (history providers, context providers, function middleware,
compaction) stay inert, because the runtime owns the loop, so the familiarity is in the types, not in what can be
plugged in; and its AG-UI hosting stays unusable for the reasons above, so the run endpoint stays Elarion's. It is not
built here: whether it is worth a dependency and a second public face is the maintainers' choice.

## Rejected alternatives

- **Keep Elarion's own items.** What ADR-0207 did, without weighing a standard: a protocol only Elarion's code reads.
- **Offer AG-UI beside the items.** Two protocols for one turn, and no consumer that needs the old one.
- **Vercel's UI message stream.** One vendor's protocol, versioned with its SDK's majors, with no interrupt and resume.
- **`AGUI.Server` over `IChatClient`, or the Agent Framework's Copilot agent and AG-UI hosting.** See the context:
  approvals and questions do not become interrupts on that path, the client owns the history, and both packages are
  previews.
- **Keep the run open while the user answers.** AG-UI closes an interrupted run, and its clients expect the resume on
  a new run; an open stream with interrupts as custom events would be a protocol of Elarion's again.
- **Let the runtime adapter emit AG-UI events.** It would keep the adapter and the protocol in one place, but parking,
  the transcript and the decision hand-off are Elarion's and need the same item stream; a second runtime, and the
  scripted runtime the tests use, would each map the protocol again.
- **Read the history from the runtime.** `CopilotSession.GetEventsAsync` answers only for a session open in the
  runtime, which needs a turn's options, and the runtime's event log is its own format. The transcript is Elarion's,
  in the store, on every node.
- **Send `MESSAGES_SNAPSHOT` at the start of a run to reload.** A reload is a read; AG-UI 1.0 has no request that reads
  a thread without running it, and a run with nothing to run is refused.
- **Change the keep-alive for every stream.** Elarion's TypeScript client does not read handler streams, and its
  client-events client listens to named topics only, so it would not notice; but an application's own `EventSource`
  code may listen for the named event, and the client-events endpoint shares the same keep-alive contract. A style per
  stream breaks nobody.
- **Wait a fixed window for parallel approvals.** The runtime's assistant message lists its tool calls, which is
  exact.
- **A timeout that tells the model nobody answered.** With nobody attached, the model's reply would reach no client.
