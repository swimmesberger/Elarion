---
type: Specification
title: "Spec 0058: agents that run the application's operations for the signed-in user"
description: "An application defines agents (instructions, the operations they may call, remote MCP tools, skills, a model) over a configured model endpoint; a signed-in user opens sessions with them, each run speaks AG-UI (text, tool calls and their results, usage, and approvals, decisions and questions as interrupts answered by a resume), every operation runs with that user's rights, and sessions belong to their user and survive a runtime crash and a move to another node."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-13T16:00:00Z }
status: draft
---
# Spec 0058: agents that run the application's operations for the signed-in user

The decision and its rejected alternatives are in
[ADR-0207](../docs/decisions/0207-an-agent-runs-the-application-s-operations-for-the-signed-in-user.md), and the
wire, AG-UI, in [ADR-0211](../docs/decisions/0211-the-agent-turn-speaks-ag-ui.md). How it is built is in the
[plan](0058-agents.plan.md).

## Intent

An application gets an assistant that acts for the person signed in. The application names a model endpoint and
defines agents: their instructions, which of its operations each may call, which tools of a remote MCP server, which
skills it ships, and the model. A signed-in user opens a session with an agent and sends messages; each run speaks
AG-UI 1.0, so any AG-UI client shows the model's text, the tool calls it makes and their results, and the tokens it
used, and answers the approvals, decisions and questions the run ends with. Every operation the agent calls
runs through the handler pipeline as the signed-in user, so authorization, validation, feature gates, idempotency and
the audit trail apply as for any other caller. Commands ask the user before they run. A session belongs to the user who
opened it, and it survives a crash of the agent runtime and, with the database store, a move to another node.

## User scenarios

### Call the application's operations as the signed-in user (P1)

- Given an agent whose tools are the `Notes` module and a user with the `reader` role, when the model calls
  `notes_list`, then the operation runs as that user and the model receives its result as JSON.
- Given the same user, when the model calls `notes_create`, which needs the `editor` role, then the model receives
  `{"error":{"code":"forbidden",…}}` and nothing is written.
- Given a user who may create notes, when the model calls `notes_create` with a title the operation's DataAnnotations
  refuse, then the model receives a validation error with the field's errors.
- Given two users with sessions on the same runtime, when both send a turn, then each operation runs as the user whose
  turn called it.
- Given an operation whose handler opts out of agents, when an agent's selection names its module, then the agent does
  not get the operation.
- Given an agent with no tool selection, then it gets no operation.

### Approve what the agent does (P1)

- Given the default policy, when the model calls a query, then it runs without asking.
- Given the default policy, when the model calls a command, then the run ends with a `tool_call` interrupt and the
  operation runs only when a resume approves it; when the resume declines it, the model is told so, with the user's
  reason, and nothing runs.
- Given an open approval, when nobody resumes it before its `expiresAt`, then the turn is cancelled, the model produces
  nothing more, the session's transcript records the call as not run, and the next run on the thread works.
- Given a run that is still streaming, when its consumer goes away, then the turn is aborted, its approvals are
  dropped and nothing runs.
- Given a previewable command, when the model calls it, then the preview runs first and the interrupt carries the
  preview's outcome; on approval the command commits with the preview's fingerprint.
- Given a previewable command, when the model's call asks for the preview itself, then the model reads the preview,
  nobody is asked and nothing is written.
- Given a resume whose approval payload carries `editedArgs`, then the run ends with `RUN_ERROR`
  `agui.edited_arguments_unsupported` and nothing acts.
- Given a command waiting for approval, when Ed loses the right to call it and then approves it, then the command is
  refused as forbidden and nothing runs: it runs with the rights of the request that approved it.
- Given a new message, when the message cannot be written to the session's transcript, then the run fails, its turn is
  cancelled, and the session's next run works.

### Own and continue sessions (P1)

- Given a session opened by Ed, when Rita lists, reads, runs, resumes or deletes it, then she gets not-found, before
  any byte of a run's stream.
- Given a session, when the runtime process dies during a turn, then the turn ends with a failure item, and the next
  turn continues the same conversation on a new runtime.
- Given the database store, when a fresh runtime on another node continues a session, then it resumes from the store
  alone.
- Given two nodes over the database store, when the resume of an approval reaches the node that does not hold the
  turn, then the run ends with `RUN_ERROR` `agui.nothing_to_resume` and the turn on the other node is untouched.
- Given a turn whose consumer goes away, then the turn is aborted.

### Speak AG-UI (P1)

- Given a session, when an AG-UI client runs it with a user message, then the run streams `RUN_STARTED`, the text,
  tool calls and their results, and ends with exactly one `RUN_FINISHED` (with the run's usage) or `RUN_ERROR`.
- Given a run input that carries earlier messages, an assistant or tool message the client made up, a system or
  developer message, tools the client declares, `context` or `state`, then none of them reaches the model; only the
  newest user message is the turn's message.
- Given a user message with an image or another non-text part, then the run ends with `RUN_ERROR`
  `agui.unsupported_content` and no turn starts.
- Given a model message with two commands, then one run ends with both approvals as interrupts; a resume that answers
  one of them ends with `RUN_ERROR` `agui.resume_incomplete` and nothing acts; one that answers both runs the approved
  call and declines the other.
- Given open interrupts, when the client sends a new message instead of a resume, then the run ends with `RUN_ERROR`
  `agui.interrupts_pending`; when the client sends a resume and nothing is open, `agui.nothing_to_resume`.
- Given an operation that fails with a declared `[RequiresDecision]`, then the run ends with an `elarion:decision`
  interrupt whose response schema lists the declared options; the tool call waits, as for an approval, and a resume
  with an option runs the operation as the user with that decision, and the model receives that result.
- Given such an operation, when the model's call already carries an answer to the decision, then the answer is dropped
  and the user is asked all the same, also under a policy that runs the call without asking.
- Given an agent whose questions are on, when the model asks the user (`ask_user`, or a remote MCP server's
  elicitation), then the run ends with an `input_required` interrupt, and the resume's answer reaches the model.
- Given a session with a conversation and an open interrupt, when the page reloads and reads the session, then it gets
  the conversation as AG-UI messages and the open interrupt.
- Given a run that streams nothing for a while, then the stream carries SSE comments, never an event a client parses.
- Given a user whose turns already run or wait on the user in as many sessions as the limit, when they start another
  turn, then the run ends with `RUN_ERROR` `agents.too_many_turns`.

### Choose how much an agent may do (P1)

- Given an agent whose definition names no access mode, when Ed opens a session with it, then the session is read-only
  and Ed cannot set it to read/write (`agents.access_mode_not_allowed`).
- Given an agent that allows read/write and starts read-only, when the model calls a command in a new session, then
  the command does not run, nobody is asked, and the model reads `agents.no_write_access` with a message it can relay;
  a query runs. When Ed switches the session to read/write, the next command asks for approval and runs once approved.
- Given a read/write session with an approval open, when Ed switches it to read-only and then approves, then the call
  is refused with `agents.no_write_access`.
- Given a read-only session, when the model calls a remote MCP tool that declares `readOnlyHint` or that the agent
  lists as read-only, then the tool runs as the approval policy says; any other remote tool is refused.
- Given Ed's session, when Rita sets its mode, then she gets not-found.

### Configure the model endpoint and remote tools (P2)

- Given a model endpoint with static headers and a header callback, when a turn runs, then every request to the
  endpoint carries both, the callback's values for that session.
- Given a remote MCP server and an agent that names one of its tools, then the agent gets that tool and no other of
  the server's, and every request to the server carries its configured and per-session headers.
- Given an agent that names a skill folder, then the agent may use that skill; an agent that names none has no skill
  tool.
- Given a model whose limits are configured, then those limits apply; given none, the endpoint's model list supplies
  them when it carries them.

## Requirements

- **FR-001**: `HandlerTransports` MUST have an `Agent` flag that `All` includes; a handler whose transports exclude it
  MUST NOT be offered to any agent.
- **FR-002**: An agent MUST get exactly the operations its tool selection names (by module, tag or operation name),
  minus any it excludes, and MUST get none when it has no selection.
- **FR-003**: An operation an agent calls MUST run through the handler pipeline in a fresh scope as the turn's user.
  A call that runs after a resume (an approved command, a decided operation) MUST run with the principal of the request
  that resumed the turn, which is the same user with the claims they hold then, not those of the request that started
  the turn.
- **FR-004**: A failed operation MUST reach the model as JSON with an `error` member carrying the code, the message and
  the error's data (validation field errors included); an unexpected exception MUST NOT reveal its message.
- **FR-005**: A bounded key derived from the session id and the tool-call id MUST be the idempotency key of an
  `[Idempotent]` operation an agent calls.
- **FR-006**: An operation an agent runs MUST record the agent session id and that key on its audit record.
- **FR-007**: The default approval policy MUST run a query without asking, ask before a command, preview a previewable
  command before asking and commit it with the preview's fingerprint; the policy MUST be replaceable. Where the
  preview comes first, a call that itself asks for the preview MUST be answered with it, without an approval. The preview,
  its fingerprint and a decision's answer MUST travel under the names the application's JSON options give them; a command
  whose preview members are not in its JSON MUST ask like any other command.
- **FR-008**: An open approval MUST end when a resume answers it, when its turn is aborted, or when its `expiresAt`
  (`InterruptTimeout`, default ten minutes after it opened) passes; at expiry the turn MUST be cancelled, not
  continued. Only an approval MUST let the operation run.
- **FR-009**: A `[RequiresDecision]` failure MUST reach the user as an `elarion:decision` interrupt whose response
  schema lists the options `[RequiresDecision]` declares, and MUST NOT be answerable by the model: an answer in
  the model's arguments MUST NOT reach the policy, the approval or the operation, and the tool's input schema MUST NOT
  offer it. A resume that picks an option MUST run the operation as the user with that decision, and the model MUST
  receive that run's result.
- **FR-010**: Every session operation MUST check that the session belongs to the calling user and tenant, and MUST
  answer not-found when it does not.
- **FR-011**: A run MUST speak AG-UI 1.0 and nothing else: `RUN_STARTED`, the text, tool calls, and for each finished
  call a `TOOL_CALL_RESULT` whose content is what the model received, and exactly one `RUN_FINISHED` or `RUN_ERROR`,
  each with the run's usage. Protocol misuse MUST end the run with `RUN_ERROR` and an `agui.*` code.
- **FR-012**: A run whose consumer goes away before it ends MUST abort its turn and drop the turn's open approvals; a run
  that ended on interrupts MUST NOT be aborted by its consumer leaving. A run that fails before it ends, writing the
  user's message to the transcript included, MUST abort its turn the same way, so no turn runs without a reader.
- **FR-013**: When the runtime's connection is lost, open turns MUST end with `TurnFailed`, and a session's next turn
  MUST continue its conversation on a new runtime.
- **FR-014**: A session MUST resume on a fresh runtime from its store alone.
- **FR-015**: The model endpoint and each remote MCP server MUST send their configured headers plus the headers a
  callback returns for the turn's user and session.
- **FR-016**: An agent MUST get a remote MCP server's tool only when it names it.
- **FR-017**: An agent MUST get the skill tool only when it names a skill folder.
- **FR-018**: The system prompt MUST be Elarion's base text followed by the agent's instructions; the base text MUST be
  replaceable.
- **FR-019**: A model's limits MUST come from configuration when configured, otherwise from the endpoint's model list
  when it carries them; the model list MUST be read at run time, and the default model MUST be `auto`. A model the
  endpoint marks as not supporting tools MUST NOT be offered, and a session on it MUST be refused; a model the endpoint
  says nothing about MUST be offered.
- **FR-020**: `Elarion.Agents.Copilot` MUST place the runtime's licence next to the runtime in build and publish
  output, and SHOULD offer an opt-in property that leaves out the in-process library.
- **FR-021**: Tests that need the runtime MUST be skipped, not failed, when the runtime is absent.
- **FR-022**: Several tool calls a model makes in one message MUST each be approved and run on their own, with their
  approvals open at once: the run MUST end once each call of the message is finished or waits for the user, on the
  runtime's list of the message's calls, not on a timing window. A resume MUST cover every open interrupt and MUST be
  refused whole, without acting, when it does not.
- **FR-023**: A tool-call id MUST reach the user and go back to the runtime exactly as the runtime gave it, whatever its
  length; anything Elarion derives from it MUST be bounded.
- **FR-024**: The server MUST own the conversation: of a run's input only the newest user message's text MUST reach the
  model, and only on a run that resumes nothing. Other messages, the client's tools, `context`, `state` and
  `forwardedProps` MUST be ignored; a non-text content part MUST be refused (`agui.unsupported_content`).
- **FR-025**: A new message while interrupts are open MUST be refused (`agui.interrupts_pending`); a resume with nothing
  open MUST be refused (`agui.nothing_to_resume`); a resume that names an interrupt that is not open MUST be refused
  whole.
- **FR-026**: An approval's resume payload MUST be `{approved, reason?}`; `editedArgs` MUST be refused
  (`agui.edited_arguments_unsupported`), never dropped.
- **FR-027**: When an agent's questions are on (the default), the runtime's `ask_user` and elicitation requests MUST
  reach the user as `input_required` interrupts with the question and a response schema, and the resume's answer, or
  its cancellation, MUST reach the runtime. The form variant's schema is the runtime's vocabulary, narrower than JSON
  Schema (strings with options, booleans, numbers, multi-select arrays; no `maxLength`, no `minimum`).
- **FR-028**: A turn that waits on the user MUST be held by a registered service between runs. A user MUST have at
  most `MaxTurnsPerUser` (default 5) turns running or waiting (`agents.too_many_turns` beyond). A waiting turn MUST be
  cancelled when one of its interrupts expires and when the host stops. It lives on the node that runs it.
- **FR-029**: Reading a session MUST answer its conversation as AG-UI messages, from a transcript Elarion keeps in the
  session store, and its open interrupts.
- **FR-030**: The run's stream MUST keep the connection alive with SSE comments, never with an event.
- **FR-031**: A session MUST have an access mode, a level (read-only, read/write), held by the server with the
  session, returned when a session is created, listed or read, and changed only by its owner.
- **FR-032**: An agent definition MUST state the most a session may be allowed and the mode a new session starts in,
  both read-only unless configured; a mode above the most MUST be refused. The most MUST also bound a session when a
  call runs, when a turn's tools are chosen and when the session is read: a session's mode is the lower of the mode its
  owner chose and the most its agent allows now, and read-only for an agent no longer defined.
- **FR-033**: In a read-only session a command, a previewable command and an operation that requires a decision MUST
  NOT run; the refusal MUST reach the model as `agents.no_write_access`. The mode MUST be read when each call runs,
  also after an approval or a decision the call waited for.
- **FR-034**: A read-only turn SHOULD be offered only the application's queries.
- **FR-035**: In a read-only session a remote MCP tool MUST run only when it declares `readOnlyHint` or the agent
  definition lists it or its server as read-only.
- **FR-036**: Read/write MUST NOT change approvals: commands still ask, previews and decisions still apply.

## Success criteria

- **SC-001**: An application adds an assistant over its existing operations with two package references, a model
  endpoint, and one agent definition.
- **SC-002**: No operation an agent calls runs with rights the signed-in user does not have.
- **SC-003**: No command runs without the user's approval under the default policy.
- **SC-004**: A user never sees, continues or deletes another user's session.
- **SC-005**: A session continues after a runtime crash and on another node without the user starting over.

## Out of scope

- The UI hook and chat panel (`elarion-ui-headless`, `elarion-ui`) and a sample; they follow this spec.
- Approving a call with edited arguments (`editedArgs`): it needs validation, the policy and a fresh preview.
- Attachments and reasoning events, MCP Apps, and a client's own tools.
- An EF-tier session store.
- Compile-time tool schemas, and a transport-neutral name for the tool invoker and schema builder.
- A runtime other than the Copilot runtime.
- One session's turns on several nodes: the turn, its approvals and the runtime's open session stay on one node, and the
  deployment routes a session to it. The relay and the turn lease that would lift this are follow-ups in the plan.
- Running the model inside the application, and any model provider other than an endpoint that speaks the
  Anthropic Messages API.

## Decisions

- [ADR-0207](../docs/decisions/0207-an-agent-runs-the-application-s-operations-for-the-signed-in-user.md)
- [ADR-0211](../docs/decisions/0211-the-agent-turn-speaks-ag-ui.md)
- [ADR-0212](../docs/decisions/0212-the-user-chooses-how-much-an-agent-may-do.md)
