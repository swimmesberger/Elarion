# Spike: AG-UI as the agent turn's wire format

Throwaway spike, 2026-12-14, on `spike/agents-agui` cut from `origin/main` at 9b2905b8. It asks one question: should the
agent turn of `Elarion.Agents` (ADR-0207, spec 0058) speak the AG-UI protocol instead of Elarion's own
`AgentTurnItem` stream? Nothing under `src/` changed; the spike is an application beside the packages.

**Recommendation: switch, with the wire as the only standard part.** AG-UI 1.0 is stable, its .NET SDK restores and
publishes cleanly with what Elarion already pins, and every item, approval, decision and question of the current turn
maps onto it. Three clients (the protocol's own `@ag-ui/client`, assistant-ui's AG-UI runtime and CopilotKit used as a
client only) drove approvals through interrupts against the same endpoint without a line of glue for Elarion. The
cost is one real change of shape: an interrupted run is a closed run, so a turn waiting on the user has to be parked
between HTTP requests instead of held open on one stream. That costs the same one-node limit the approval broker has
today, nothing more. The amendments are listed at the end. Offering AG-UI only beside the current stream would keep
two protocols for one turn, with no consumer that needs the old one.

## What is here

| Path | What it is |
| --- | --- |
| `AguiSpike/AgUi/RunAgUi.cs` | `RunAgUi`, an Elarion `IStreamHandler<AgUiRunRequest, JsonElement>` behind `[RequireAuthenticated]`: takes a `RunAgentInput`, runs or resumes the turn, writes AG-UI events |
| `AguiSpike/AgUi/TurnEventMapper.cs` | `AgentTurnItem` to AG-UI events |
| `AguiSpike/AgUi/TurnBridge.cs` | Parks a turn whose run ended on interrupts; a reaper aborts it when its interrupts expire |
| `AguiSpike/Questions/QuestionTurns.cs` | Questions to the user (`ask_user`) as `input_required` interrupts, straight on the runtime SDK, because Elarion has no question item yet |
| `AguiSpike/Modules/NotesModule.cs` | A query, a command and a `[RequiresDecision]` command for the agent to call |
| `AguiSpike/FakeModel/` | The tests' fake model endpoint on a loopback port. No model provider was called |
| `web/` | React page on `@ag-ui/client` with hand-written components: chat, approvals, decision form, two question panels |
| `web-alt/` | The same agent under assistant-ui's AG-UI runtime and under CopilotKit, plus a React-only baseline for weight |

Run it: build the web pages (`npm install --ignore-scripts && npm run build` in `web/`, `npx vite build` in
`web-alt/`), then start `AguiSpike` with `COPILOT_CLI_PATH` set to a runtime binary and
`ASPNETCORE_URLS=http://127.0.0.1:5380`. Pages: `/app/index.html`, `/alt/assistant.html`, `/alt/copilotkit.html`. The
user comes from the `X-Spike-User` header (a development stand-in for sign-in).

## Answers

### 1. Status of 1.0, interrupts and resume

AG-UI 1.0 was released on 2026-09-17. Interrupts and resume are part of the stable 1.0 spec
(`docs/spec/1.0/basic/patterns/interrupt-resume.mdx` and `spec/1.0/schema.json`), not a draft:
`RUN_FINISHED.outcome` is `success`, `interrupt` (with `interrupts[]`) or `cancelled`; `RunAgentInput.resume[]`
answers them by `interruptId` with `status` `resolved` or `cancelled` and a `payload`. The rules that matter here:

- An interrupted run is a closed run. The answer arrives as a new run on the same thread.
- The resume must cover every open interrupt. A producer that receives an uncovered one must not act; it may fail the
  run or interrupt again. Pending interrupts block new input.
- Reasons are `tool_call`, `input_required`, `confirmation`, or `<framework>:<name>`. An approval answers
  `{approved, editedArgs?}`; `"ag-ui:tool-execution": "server"` in the metadata marks a tool the server runs. In the
  resumed run the server emits `TOOL_CALL_RESULT` for the original `toolCallId` without restarting the call.
- `expiresAt` is a string, ISO 8601 by convention. `responseSchema` is JSON Schema for the payload.

Usage (`TokenUsage` on `RUN_FINISHED` and `RUN_ERROR`), multimodal input parts, reasoning events and sub-agent events
are in the same 1.0 schema.

### 2. .NET fit

- Packages `AGUI.Abstractions`, `AGUI.Formatting`, `AGUI.Server`, `AGUI.Client` are at 1.0.1 (2026-10-12), MIT.
  TFMs net10.0, net9.0, net8.0, netstandard2.0, net472; `IsAotCompatible` for net7.0 and later.
- They restore on net11.0. `AGUI.Abstractions` asks for `Microsoft.Extensions.AI.Abstractions >= 10.6.0`; the
  runtime SDK already pulls 11.0.1, so the graph resolves to 11.0.1 with no warning and **no pin change**. Checked
  with and without `AGUI.Server`.
- The spike needs only `AGUI.Abstractions` (event and input types, a source-generated `JsonSerializerContext`) and
  `AGUI.Formatting` (an SSE writer). `AGUI.Server` is ASP.NET glue for `IChatClient`/`AIAgent`; not needed.
- NativeAOT: see [AOT publish](#aot-publish).

### 3. Emitting from Elarion's own source, without `IChatClient`

There is no need to wrap the runtime in `IChatClient`. The event types are plain classes; build them from the turn's
items and either:

- serialize each with `AGUIJsonSerializerContext.Default.BaseEvent` and let Elarion's own SSE stream write it (what
  `RunAgUi` does: `IStreamHandler<…, JsonElement>` through `ElarionHttpResults.ToStreamResult`; the wire is AG-UI's
  `data: <json>` frames), or
- hand an `IAsyncEnumerable<BaseEvent>` to `new SseEventStreamFormatter().WriteAsync(events, stream, ct)` (what the
  question endpoint does).

The input is `RunAgentInput`, deserialized with `AGUIJsonSerializerContext.Default.RunAgentInput`. Both paths are
source-generated JSON, AOT-safe.

### 4. Mapping of every `AgentTurnItem`

| Item | AG-UI |
| --- | --- |
| (turn starts) | `RUN_STARTED {threadId = session id, runId}` |
| `AgentTextDelta` | `TEXT_MESSAGE_START` (role assistant, new message id) on the first delta, then `TEXT_MESSAGE_CONTENT` |
| `AgentToolCallStarted` | closes open text; `TOOL_CALL_START {toolCallId, toolCallName}`, `TOOL_CALL_ARGS` (the raw arguments), `TOOL_CALL_END`; metadata `elarion:operation` |
| `AgentToolCallFinished` | `TOOL_CALL_RESULT {toolCallId, content}`. Elarion's item has no result, only success and an error code, so the content is `{"succeeded", "errorCode"}` |
| `AgentApprovalRequested` | an interrupt on `RUN_FINISHED`, reason `tool_call`, see 5 |
| `AgentDecisionRequired` | an interrupt on `RUN_FINISHED`, reason `elarion:decision`, see 5 |
| `AgentUsage` | summed per model into `RUN_FINISHED.usage` / `RUN_ERROR.usage` (`inputTokens` includes cache reads and writes, which an Anthropic-style endpoint reports apart; `cachedInputTokens`, `cacheWriteInputTokens` carry them) |
| `AgentTurnEnded` | closes open text (emits the final text as a whole message if nothing streamed); `RUN_FINISHED` with outcome `success`, or `interrupt` when interrupts are open |
| `AgentTurnFailed` | `RUN_ERROR {message, code, usage}` |

Nothing is lost. Two gaps on Elarion's side showed: the tool result content (the UI can only say succeeded/failed)
and the decision's options (below).

### 5. Approvals as interrupts, end to end

Ran with curl and with three browser clients. A command call ends the run with
`RUN_FINISHED {outcome: interrupt}` carrying `{id = toolCallId, reason: "tool_call", toolCallId, message,
responseSchema {approved, reason}, expiresAt, metadata {"ag-ui:tool-execution": "server", elarion:operation,
elarion:arguments, elarion:preview}}`. The turn itself is not ended: it is parked, still awaiting the approval broker.
The resume `{interruptId, status: resolved, payload {approved: true}}` answers the broker
(`AgentSessions.AnswerApprovalAsync`), the run streams `TOOL_CALL_RESULT` and the rest of the turn.

| Requirement | Result |
| --- | --- |
| FR-008 answered / declined | Approve runs the call (note created as the signed-in user); decline and `cancelled` reach the model as `approval.declined` with the reason |
| FR-008 timeout | `expiresAt` = the broker's deadline. With a 60 s timeout the model got `approval.unavailable`; a reaper aborts the parked turn 5 s after its last interrupt expires; a late resume gets `RUN_ERROR agui.nothing_to_resume`; the next message works. **Gap:** the model's reply to the expiry reached no client, since nobody was attached. Show it on the next run, or snapshot it, if it matters |
| FR-012 consumer gone | Curl cut off mid-run: the turn was aborted (logged), the next turn worked. A run that ends on interrupts settles, so closing the connection after `RUN_FINISHED` does not abort |
| FR-022 parallel calls | Two calls in one model message gave two interrupts in one `RUN_FINISHED`. A resume covering one gave `agui.resume_incomplete` (spec rule); one covering both ran one and declined the other, and the model saw both |
| FR-009 decision | After approval the operation failed with `DecisionRequired`; the run ended on an interrupt, reason `elarion:decision`, metadata carrying operation, code and arguments. The resume `{option}` ran the operation from the resume, with `decisions:[{code, option}]` merged into the arguments, through `AgentToolInvoker` as the user, and `TOOL_CALL_RESULT` showed `{"id":1,"scope":0}`. The model only ever saw `decision.required` |
| Rule 4 | A new message while interrupts are open: `RUN_ERROR agui.interrupts_pending` |
| FR-010 | Another user's resume or run on the thread: 404 `agents.session_not_found` before any stream byte |

**Decision options gap.** The options `[RequiresDecision(Options = typeof(…))]` declares are in the operation's route
metadata, but `AgentTool` keeps only the decision codes, and `AgentDecisionRequired.Data` is whatever payload the
handler passed to `AppError.DecisionRequired` (null in the spike). So the interrupt's `responseSchema` could not offer
an `enum` and the form showed free text. The current stream has the same gap; AG-UI only makes it visible.

**Parallel approvals, one heuristic.** The runtime asks for parallel approvals one after another, so the bridge
waits 250 ms after the first for more before closing the run. Wrong timing gives two runs ending on one interrupt
each, which is still correct, only less tidy. A real implementation should ask the runtime how many calls are
outstanding instead.

**One-node limit.** The parked turn is a task in one node's memory, and the resume has to reach that node. That is
the constraint today as well (`AgentApprovalBroker` is in memory and `agents.approvals.answer` must reach the node with
the open stream), so AG-UI adds nothing new here: sticky routing by thread, or a forwarding seam, at the
1–10 node tier. What does change: a turn may now sit with no HTTP request open, so its lifetime needs an owner
(the reaper) instead of the request.

### 6. Questions to the user as `input_required` interrupts

Ran against the runtime SDK directly, because `Elarion.Agents` turns questions off and has no item for them.

- **Plain variant** (`OnUserInputRequest`): the model's `ask_user {question, choices}` became an interrupt
  `{reason: input_required, message: question, responseSchema {answer: string, examples: choices}}` (`enum` instead
  when `AllowFreeform` is false). The resume `{answer: "blue"}` reached the model as "User selected: blue". Also
  driven from the browser.
- **Form variant** (`AskUserVariant.Elicitation`, `OnElicitationRequest`): the model sends a JSON-Schema-like form;
  it went through as `responseSchema` unchanged and the resume's payload went back as the content
  (`title=Groceries, priority=high, urgent=true` reached the model). The runtime accepts a narrower vocabulary than
  JSON Schema: string (with `enum`/`oneOf`), array multi-select, boolean, number; no `maxLength`, no `minimum`, no extra
  members. Anything else is refused as "User cancelled the request". `required` came through as null although the
  model sent it.

Adopting this in `Elarion.Agents` needs a question item (or straight to the interrupt) and the handler wiring in
`CopilotAgentRuntime`; the parking is the same as for approvals.

### 7. Threads and history

`threadId` is the agent session id; `runId` is fresh per run. Elarion keeps no message list of its own: the runtime
holds the conversation and the store resumes it (FR-014). So the server reads only the last user message of
`RunAgentInput.messages` and ignores the rest. The clients still send the whole list; that is allowed and costs
bytes only. `MESSAGES_SNAPSHOT` was not emitted. A client that reloads would need one: the runtime SDK has
`CopilotSession.GetEventsAsync`, which Elarion does not expose yet. FR-010 holds before the stream starts (above).
CopilotKit makes up its own thread id unless one is given (`<CopilotChat threadId>`), and gets the 404 until it is.

### 8. Endpoint shape, auth, dispatch scope, audit

One `POST` taking `RunAgentInput` and answering `text/event-stream`. In the spike it is an ordinary Elarion stream
handler mapped by hand (`MapPost("/agui")` to `ToStreamResult`), so authentication, `[RequireAuthenticated]`, the
dispatch scope (`ICurrentUser`, `AgentCaller.Principal`), ProblemDetails before the stream, and cancellation on
disconnect all stay what they are. The operation an approved or decided call runs goes through
`AgentToolInvoker` with an `AgentCall` (session id and tool-call id), so its audit record is the same as today's. The
`agents.approvals.answer` operation is not needed by an AG-UI client; it can stay for other consumers.

**Keep-alive breaks `@ag-ui/client`.** Elarion's stream writes `event: elarion.keepAlive` with an empty `data:` line
every 15 s. The protocol's client parses every `data:` frame as JSON and fails the whole run on the empty one
(reproduced in Node: `SyntaxError: Unexpected end of JSON input`). A frame without a `data:` line, or an SSE comment
(`: keep-alive`), passes. The spike's runs were shorter than 15 s, so this did not show in the browser, but any long
turn (an approval waits up to ten minutes today) would hit it. Fix on Elarion's side: write the keep-alive as an SSE
comment.

### 9. Attachments and reasoning

Not run. From the 1.0 schema: user messages take content parts, `TextInputPart` plus `ImagePart`, `AudioPart`,
`VideoPart`, `DocumentPart`, each with a `url`, inline `data` or a `file` id source. `AgentTurnRequest` is text only,
so attachments are new work on Elarion's side, not on the protocol's. Reasoning has its own events
(`REASONING_START`, `REASONING_MESSAGE_*`, `REASONING_END`, plus encrypted content for round-tripping);
Elarion emits no reasoning items today, and the runtime's reasoning events would map one to one when it does.

### 10. A real client

All three ran in the built-in browser against the same `/agui` endpoint and the same session, user and fake model.

| Client | Result | Licence | Weight (min / gzip, JS+CSS) |
| --- | --- | --- | --- |
| React baseline | | MIT | 214 KiB / 66 KiB |
| `@ag-ui/client` 1.0.5 with hand-written components | streamed text, tool calls and results, two parallel approvals (approve one, decline one, one resume), the decision form, both question panels | MIT | 545 KiB / 143 KiB |
| `@assistant-ui/react` 0.15 with `@assistant-ui/react-ag-ui` 0.1.15 | two parallel approvals through `useAgUiInterrupts` / `useAgUiSubmitInterruptResponses`, one resume; also has `useAgUiSteerAway` (cancel open interrupts and send a new message) | MIT | 1,102 KiB / 303 KiB |
| `@copilotkit/react-core` 1.92 v2, client only (`selfManagedAgents`, no CopilotKit runtime) | two parallel approvals through `useInterrupt` (approve one, cancel the other, one combined resume); needs the session as `threadId` | MIT; no licence key needed, no outside host contacted | 16,532 KiB / 3,700 KiB, plus 1 MiB of fonts |

The page is the AG-UI part. The interrupt UI is about 60 lines on the plain client and about 20 on either library.
assistant-ui's AG-UI runtime is real and implements 1.0 interrupts and resume. CopilotKit works as a pure client but
brings markdown, KaTeX and its generative-UI renderers along; its `node_modules` with assistant-ui is 609 MB.

## AOT publish

`dotnet publish -c Release -f net11.0 -r osx-arm64 -p:SpikeAot=true` (the repository treats warnings as errors):

- First attempt: 8 diagnostics (IL2026, IL3050), all in the copied fake model endpoint (`JsonArray.Add<T>` with a
  `JsonObject`), a test helper, not part of the turn. None in `AGUI.*`, the bridge, the mapper or the question code.
- After a cast in the fake: **0 IL warnings**, native binary built.
- The native binary ran an approval round trip (interrupt, resume, `TOOL_CALL_RESULT`, model text) and both question
  variants (plain answer and form) against the fake. So AG-UI's own serialization, the formatter and the elicitation
  schema all work under NativeAOT.

## What did not run

- Attachments and reasoning (no source on Elarion's side; answered from the schema).
- `MESSAGES_SNAPSHOT` and a reload of the page mid-conversation.
- A keep-alive frame in the browser (reproduced in Node instead).
- Several nodes. The one-node limit is argued, not tested.
- A real model endpoint: the tests' fake throughout, so no claim about a real model's use of `ask_user`.

## If Elarion switches: amendments

**ADR-0207** (a new ADR superseding the part of it about the stream, or an amendment while it is still Proposed):

- The turn speaks AG-UI 1.0: `RUN_STARTED`, text, tool-call and `RUN_FINISHED`/`RUN_ERROR` events with usage, in
  place of `AgentTurnItem` on the wire. `AGUI.Abstractions` and `AGUI.Formatting` become dependencies of the package
  that maps the turn (`Elarion.Agents`, or an `Elarion.Agents.AgUi` sibling if the core should stay free of it).
  Rejected alternative: keep Elarion's items (a protocol of its own with no client), or offer both (two protocols for
  one turn).
- Approvals and decisions are interrupts: a run waiting on the user ends with `outcome: interrupt`; the answer is a
  resume on the next run of the same thread. The turn is parked between runs and owned by a timer, not the request.
  Reasons: `tool_call` for approvals, `elarion:decision` for decisions, `input_required` for questions.
- The one-node constraint is stated: a parked turn lives where it started.
- The keep-alive is an SSE comment.

**Spec 0058:**

- FR-009: "streamed to the user as an interrupt with reason `elarion:decision` whose response schema lists the
  options declared by `[RequiresDecision]`", which means `AgentTool` keeps them from the route metadata and the item
  carries them.
- FR-011: restated in AG-UI events; `TOOL_CALL_RESULT` carries the operation's result (or the error), which the item
  lacks today.
- FR-012: a consumer that goes away mid-run aborts the turn; a run that ended on interrupts is not aborted by its
  consumer leaving, and its turn ends when its interrupts expire.
- FR-022: parallel calls end one run with one interrupt each; a resume must cover all of them; one that does not is
  refused without acting.
- New: a new message while interrupts are open is refused (`agui.interrupts_pending`), or cancels them, the
  protocol leaves that to the producer.
- New, when questions are turned on: `ask_user` becomes an `input_required` interrupt; the form variant's schema is
  the runtime's subset.
- `agents.approvals.answer` stays or goes; nothing in AG-UI needs it.
