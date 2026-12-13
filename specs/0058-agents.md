---
type: Specification
title: "Spec 0058: agents that run the application's operations for the signed-in user"
description: "An application defines agents (instructions, the operations they may call, remote MCP tools, skills, a model) over a configured model endpoint; a signed-in user opens sessions with them, each turn streams text, tool calls, approvals and usage, every operation runs with that user's rights, and sessions belong to their user and survive a runtime crash and a move to another node."
generated: { by: claude-code/claude-opus-5-5, at: 2026-12-13T16:00:00Z }
status: draft
---
# Spec 0058: agents that run the application's operations for the signed-in user

The decision and its rejected alternatives are in
[ADR-0207](../docs/decisions/0207-an-agent-runs-the-application-s-operations-for-the-signed-in-user.md). How it is
built is in the [plan](0058-agents.plan.md).

## Intent

An application gets an assistant that acts for the person signed in. The application names a model endpoint and
defines agents: their instructions, which of its operations each may call, which tools of a remote MCP server, which
skills it ships, and the model. A signed-in user opens a session with an agent and sends turns; a turn streams the
model's text, the tool calls it makes, the approvals it needs and the tokens it used. Every operation the agent calls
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
- Given the default policy, when the model calls a command, then the turn streams an approval request and the
  operation runs only when the user approves; when the user declines, the model is told so and nothing runs.
- Given a pending approval, when nobody answers within the timeout, then the model is told no one was available and
  nothing runs.
- Given a pending approval, when the turn is aborted, then the approval is dropped and nothing runs.
- Given a previewable command, when the model calls it, then the preview runs first and the approval request carries
  the preview's outcome; on approval the command commits with the preview's fingerprint.

### Own and continue sessions (P1)

- Given a session opened by Ed, when Rita lists, continues, answers an approval in or deletes it, then she gets
  not-found.
- Given a session, when the runtime process dies during a turn, then the turn ends with a failure item, and the next
  turn continues the same conversation on a new runtime.
- Given the database store, when a fresh runtime on another node continues a session, then it resumes from the store
  alone.
- Given two nodes over the database store, when the answer to an approval reaches the node that does not run the turn,
  then it is refused with `agents.approval_not_found` and a message that names that cause.
- Given a turn whose consumer goes away, then the turn is aborted.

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
- **FR-004**: A failed operation MUST reach the model as JSON with an `error` member carrying the code, the message and
  the error's data (validation field errors included); an unexpected exception MUST NOT reveal its message.
- **FR-005**: A bounded key derived from the session id and the tool-call id MUST be the idempotency key of an
  `[Idempotent]` operation an agent calls.
- **FR-006**: An operation an agent runs MUST record the agent session id and that key on its audit record.
- **FR-007**: The default approval policy MUST run a query without asking, ask before a command, preview a previewable
  command before asking and commit it with the preview's fingerprint; the policy MUST be replaceable.
- **FR-008**: A pending approval MUST end when answered, when its turn is aborted, or when its timeout (default ten
  minutes) passes; only an approval MUST let the operation run.
- **FR-009**: A `[RequiresDecision]` failure MUST be streamed to the user as a decision item and MUST NOT be answerable
  by the model.
- **FR-010**: Every session operation MUST check that the session belongs to the calling user and tenant, and MUST
  answer not-found when it does not.
- **FR-011**: A turn MUST stream text deltas, tool-call starts and ends, approval requests, usage, and exactly one end
  item: `TurnEnded` or `TurnFailed`.
- **FR-012**: A turn whose consumer goes away MUST be aborted, and its pending approvals dropped.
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
  approvals open at once.
- **FR-023**: A tool-call id MUST reach the user and go back to the runtime exactly as the runtime gave it, whatever its
  length; anything Elarion derives from it MUST be bounded.

## Success criteria

- **SC-001**: An application adds an assistant over its existing operations with two package references, a model
  endpoint, and one agent definition.
- **SC-002**: No operation an agent calls runs with rights the signed-in user does not have.
- **SC-003**: No command runs without the user's approval under the default policy.
- **SC-004**: A user never sees, continues or deletes another user's session.
- **SC-005**: A session continues after a runtime crash and on another node without the user starting over.

## Out of scope

- The UI hook and chat panel (`elarion-ui-headless`, `elarion-ui`) and a sample; they follow this spec.
- An EF-tier session store.
- Compile-time tool schemas, and a transport-neutral name for the tool invoker and schema builder.
- A runtime other than the Copilot runtime.
- One session's turns on several nodes: the turn, its approvals and the runtime's open session stay on one node, and the
  deployment routes a session to it. The relay and the turn lease that would lift this are follow-ups in the plan.
- Running the model inside the application, and any model provider other than an endpoint that speaks the
  Anthropic Messages API.

## Decisions

- [ADR-0207](../docs/decisions/0207-an-agent-runs-the-application-s-operations-for-the-signed-in-user.md)
