---
type: Architecture Decision Record
title: "ADR-0212: The user chooses how much an agent may do"
description: "An agent session has an access mode its owner chooses, read-only or read/write, under a ceiling the agent definition sets; read-only is the default; the mode is the server's, kept with the session, and enforced when each tool call runs."
status: draft
---
# ADR-0212: The user chooses how much an agent may do

- Status: Proposed
- Date: 2026-12-14
- Related: [ADR-0207](0207-an-agent-runs-the-application-s-operations-for-the-signed-in-user.md),
  [ADR-0211](0211-the-agent-turn-speaks-ag-ui.md), [spec 0058](../../specs/0058-agents.md)

## Context

An agent may call every operation its definition chooses that the user may call, and a command asks for approval
first (ADR-0207). That leaves the user one lever, per call. A user who wants the agent to look things up, and nothing
else, has to decline every command the model tries, and an application cannot offer an agent that starts harmless and
is given more only when its user says so.

## Decision

1. **A session has an access mode, a named level.** `AgentAccessMode` has two levels, `ReadOnly` and `ReadWrite`,
   ordered by power, so a further level (for example writing without asking) can follow without a new switch. A level
   is not a boolean because the second axis exists already: approvals. Read/write changes nothing about them; commands
   still ask, previews and decisions still apply.
2. **The server holds it, with the session.** The mode is part of the session's ownership record in
   `IAgentSessionStore` (a property of `AgentSession`, a column of `elarion_agent_sessions`, from version 2 of the
   `Elarion.Agents` migration stream), returned when a session is created, listed or read, and changed by
   `agents.sessions.setAccessMode`, which only the session's owner reaches. It survives a reload, and there is one
   authority.
3. **The application sets the ceiling, the user chooses under it.** An agent definition says the most a session may be
   allowed and the mode a new session starts in (`AccessMode(highest, initial)`). Both default to read-only, the least
   power: an application that says nothing gets agents that only read, and raising an agent's power is a line someone
   wrote. A mode above the ceiling is refused (`agents.access_mode_not_allowed`, forbidden), and the user's own
   permissions bound every level, as before. The ceiling also bounds a stored session wherever the mode is used (a
   call, a turn's tools, the session's view): a session's mode is the lower of what its owner chose and what the
   agent's current definition allows, and an agent no longer defined allows read-only. An application that lowers an
   agent's ceiling in a new deployment lowers every session with it, without rewriting them; raising it again gives
   back what owners chose.
4. **Read-only means the application's queries.** `AgentTool.IsQuery` decides: commands, previewable commands and
   operations that require a decision are not run.
5. **Enforced when the call runs.** The turn host reads the mode from the store at every point where a command would
   run: before its preview and its approval (so nobody is asked about a call that cannot run), after the approval, and
   before a decided call runs again. The mode is not the turn's: an owner who switches to read-only while an approval
   waits has that approval's call refused. A refused call answers the model `agents.no_write_access`, with a message
   that says the user has not given write access and can switch, so the model tells the user rather than retries. The
   second layer: a read-only turn is offered only queries. The runtime reopens its session when a turn's tools change,
   so the set follows the mode from the next turn on; a turn already running keeps the tools it started with, and the
   refusal covers it. A command the turn was not offered is still answered by the mode check, so it runs if the owner
   has switched to read/write since.
6. **Remote MCP tools go by their hint or the definition.** They are not the application's operations, so query and
   command do not apply. In a read-only session a remote tool runs when it declares MCP's `readOnlyHint` or the
   definition lists it (or its server) with `ReadOnlyMcpTools`; otherwise it needs read/write. The runtime reports the
   hint on its permission request (`PermissionRequestMcp.ReadOnly`), which is where Elarion decides, so it is enforced
   there. The runtime cannot filter a server's tools by the hint before the model sees them (it learns the hint only
   when a call asks), so the remote tools stay offered and the permission handler refuses.

## Consequences

- Breaking for an application that defines agents: an agent that named no mode could run commands before; it is now
  read-only until its definition says `AccessMode(AgentAccessMode.ReadWrite, …)`.
- A custom `IAgentSessionStore` implements `SetAccessModeAsync` and keeps `AgentSession.AccessMode`. A session stored
  before modes existed reads as read-only.
- Each command checks the store once or twice more. At the scale Elarion targets that is a primary-key read per call.
- On more than one node the mode is in the shared store, so a switch on one node applies to a turn on another.

## Concept map

Agent Framework has no counterpart: its nearest is a per-function approval requirement, which Elarion's approval
policy already covers. AG-UI has none either: its `state` is shared with the client, which is the party this mode
limits, and its `forwardedProps` are the client's too. An Elarion operation is the right carrier: the server is the
authority, and a reload reads it with the session.

## Rejected alternatives

- **A boolean `readOnly`.** It cannot grow a third level without a second flag.
- **The mode in AG-UI's `state` or `forwardedProps`.** The client would assert its own limits, every run would have to
  carry it, and a reload would lose it.
- **The mode as the turn's, fixed when the turn starts.** An approval answered after the owner switched to read-only
  would still run, the opposite of what the switch means.
- **Only not offering commands.** The tool set of a running or parked turn cannot change, and a model can name a tool it
  was not offered; filtering alone is no guarantee.
- **Read/write as the default.** It keeps today's power without anyone deciding it; an agent's power to change data
  should be something an application grants.
