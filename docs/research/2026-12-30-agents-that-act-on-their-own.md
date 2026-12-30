---
type: Research note
title: "Agents that act on their own inside an application"
description: "How OpenAI's dots, OpenBot, OpenClaw, NanoClaw, Entra, Copilot Studio, Agentforce, ServiceNow, Google Workspace, Linear, GitHub, Notion and Intercom let an agent act without a person in the chat: whose rights it has, what wakes it, how it is told what to do, how it reports and whom it asks; what Elarion has of that, what it lacks, and a proposal."
generated: { by: claude-code/claude-opus-5-6, at: 2026-12-30T12:30:00Z }
status: draft
stale_after: 2027-06-30
---
# Agents that act on their own inside an application

- Status: research input. This is not a decision, and nothing of the proposal is built.
- Question: an [agent](../capabilities/agents.mdx) of Elarion is a conversation partner of the signed-in user. What would an agent look
  like that nobody talks to: it wakes when a mail arrives or somebody creates an entry, prepares things within limits (it may write
  drafts and may never send), and people see what it did and are asked when it needs them?
- Method: public pages and repositories, read by three agents on 2026-12-30, then compared with Elarion's code at `aadff00aa`. Nothing
  was run. A claim carries the key of its source, which resolves under [Sources](#sources). **(extract)** marks a page read only through a
  search engine's extract, **(secondary)** a forum or a community article, **(inferred)** a conclusion of this note.

## Summary

1. **Such an agent gets a principal of its own**, with its own roles, and a named person or role who is responsible for it and lends it
   no rights. An agent that works *for* a person is another kind: it has that person's rights, cut down.
2. **What it may never do is a permission it does not hold**, not a sentence in its instructions. Every vendor that writes about it says so.
3. **It does not message everybody.** What it did stands on the record it worked on and on a page per agent. Only what needs a person
   goes to a person.
4. **It asks an audience**: a person, a role or a group. The first answer counts, and silence is never a yes.
5. **It does not wait in memory.** The run ends, the question is a row, and the answer continues the work.
6. **Elarion has most of the parts.** Four are missing: a run without a signed-in user, a question to an audience that lasts for days, a
   record of runs, and a way to see that an event came from the agent's own write.

## How others do it

### Whose rights it has

| | Unattended work runs as | Who is responsible |
| --- | --- | --- |
| Entra Agent ID | The agent's own identity, or a person's rights cut down by the agent's; choose per operation [entra-plan] | A sponsor, required [entra-sponsor] |
| ServiceNow | The invoking user by default, with a list of roles that cuts them down; or an "AI user", a row of the user table with roles [snow-user] [snow-mask] | Not found |
| Agentforce | An employee agent as the person who asks, a service agent as itself [sf-actions] | An owner [sf-trust] |
| Google Workspace | Personal agents as the person; "team minis", announced, with an account and address of their own that see only what is shared with them [google-agents] | The agent's manager |
| Copilot Studio, standard | The **maker's** credentials, for every event trigger [cs-triggers] | The maker |
| Notion, GitHub shared automations | The agent's own access [notion-security] [gh-automations] | Those who manage it |
| OpenAI dots | The owner's connected accounts. "Specialist dots" with their own identity exist only as pilots, and how they work is not public [dots] | The owner |
| OpenBot | The person who created the routine, "not as the Bot" [openbot-routines] | That person |
| OpenClaw | The job's owner, checked again at each run; when the owner is gone, the job does not run [claw-cron] | The owner |
| Asana | Bounded by the person who triggers it [asana] | The people who may trigger it |

- **They agree that the agent is always recognisable as itself**, and that running on the maker's credentials is a risk. Microsoft
  documents that risk [cs-triggers], and its newer harness runs the agent once per person who activates it [cs-newtrigger].
- **They disagree about a row in the user table.** Entra advises against user accounts for agents and has one only for resources that know
  nothing but users, such as a mailbox [entra-plan] [entra-users]. ServiceNow, Agentforce (extract) [sf-agentuser] and Google make it a
  user, because there permissions and sharing hang on users.
- **"Bounded by whoever triggers it" has no answer when a mail or a schedule triggers.** (inferred)

### What wakes it

Events of records, mails and schedules, everywhere. The careful products put steps in front of the model:

- **An exact filter first.** OpenBot matches up to ten rules, or lets a small model see only the event and the condition; a burst becomes
  one look [openbot-proactivity], and one event never starts two runs [openbot-routines]. NanoClaw runs a script that answers `wakeAgent: false`, and refuses
  more than four runs a day without one [nano-tasks].
- **OpenClaw gave up its heartbeat.** Early in 2026 it woke the agent every 30 minutes to look around [claw-heartbeat-old]. `HEARTBEAT.md`
  is no longer read; a check is an ordinary job, and the default one ships turned off [claw-heartbeat].
- **An event carries the rights of its origin.** OpenClaw's critical advisory of March 2026: the background wake inherited the owner's
  rights [claw-ghsa-heartbeat].
- **Loops are poorly covered.** Linear and GitHub ignore events of bots [linear-automations] [ghaw-limits]. ServiceNow counts how often a
  trigger fires for one record, and only warns by default (secondary) [snow-loops]. Salesforce says that "a runaway agent has no natural
  throttle" [sf-headless]. **No product documents how it keeps an agent from waking on what it wrote itself, or two agents from waking each
  other.**
- **A crashed run is not repeated blindly.** OpenClaw does not retry one that may already have delivered, and shows "Unknown" [claw-cron].

**By the clock, at OpenBot.** A *routine* is an instruction with five cron fields and a time zone, stored as data and made on a page or by
asking a bot. One server at a time holds a lock in PostgreSQL and looks every 30 seconds for what is due; a run is claimed under a key
with the minute it was due, so it starts once. A routine comes at most every 15 minutes, a person has at most 20 of them switched on, and
ten failures in a row switch one off. Times that passed while a server was down are skipped, and on a desktop they lead to one run. Each
run gets the conversation of the runs before it [openbot-routines]. A *proactive check* is the kind that only looks and tells, on a
schedule or when an event arrives [openbot-proactivity].

**Which protocols cover it.**

| Protocol | What it covers | Waking an agent |
| --- | --- | --- |
| AG-UI | A run, from whoever starts it to whoever watches it | Nothing of its own: no schedule and no event was found in its documentation [agui-docs]. OpenBot starts a bot it is connected to with an ordinary run [openbot-proactivity]. |
| MCP Events | A server lists its event types; a client subscribes and gets them by asking, over an open stream or as a signed webhook. An extension, final; the pull request was merged on 2026-11-19 [mcp-events] [mcp-events-pr]. | By events, between two systems. It has no schedule, promises no transaction, and leaves what happens with the model to the client. The C# SDK has an open issue for it [mcp-events-csharp]. |
| Cron and the names of time zones | How a schedule is written | The notation OpenBot stores and Elarion's `[Schedule]` reads. |

OpenBot has no protocol for this that others could adopt: its routines are operations of its own HTTP API [openbot-schedules]. What can be
taken from it are the notation and the rules above.

### How it is told what to do

- **In plain language, by the people who manage it**, in an editor, with versions that can be put back at Linear, Notion and, for one of its
  agents, OpenBot [linear-automations] [notion-agents] [openbot-proactivity]. Agentforce locks an activated version (extract) [sf-activate].
- **Nothing runs until somebody turns it on.** New routines start paused at OpenBot, with a test that simulates the writes
  [openbot-routines]; at Copilot Studio nothing acts before it is published [cs-triggers].
- **Instructions are not a limit.** Microsoft: "Don't rely on instructions … to prevent unauthorized actions" [cs-autonomous]. Salesforce calls
  instructions that ask for approval "recommendations within the reasoning process" [sf-trust]. OpenAI follows its Custom Rules on a
  best-effort basis [dots-controls].

### May draft, never send

- **GitHub's agentic workflows** are the clearest model. The agent has read permissions and *requests* a write as structured output; a
  separate job with its own permission checks, limits and executes it. "Nothing to do" is an output of its own [ghaw-outputs].
- **Notion** has *Draft*, *Send* and *Require confirmation* as separate permissions of a mail connection [notion-mail]. **Google** has an
  admin setting under which flows may create drafts and mail their creator, and nobody else [google-flows]. OpenAI: asking for a draft does
  not authorize sending it [dots-start].
- **Approving is a convenience, not a boundary.** GitHub says that of its own approvals: an agent that holds the permission can act directly
  [gh-rationale]. So the permission must be missing.
- **An agent woken by a mail reads what a stranger wrote.** Meta's Rule of Two lets an agent have at most two of: untrusted input, sensitive
  data, and changing state or communicating. Its example of a mail agent sends only to trusted recipients or after a person checked the draft
  [meta]. A plan fixed beforehand protects *which* actions run, not what they contain [patterns], so a draft can still carry what the mail
  asked for, and the reviewer has to see the mail beside it. (inferred)

### How people see what it did

| Place | Examples |
| --- | --- |
| **The record it worked on**, first | Linear's sessions and comments on the issue [linear-interaction], Jira's agent sessions [jira-coding], Agentforce's timeline (extract) [sf-sdr] |
| **A page of the agents and their runs** | GitHub's Agents tab [gh-manage], Notion's Activity per agent: trigger, actions, errors [notion-agents], OpenBot's "Recent looks", which also shows what did *not* wake it [openbot-proactivity], Google's Activity: every action taken, also those the agent's answer does not mention [google-approvals] |
| **One list of what needs a person** | OpenBot's "Needs you" [openbot-proactivity], Intercom's "Needs teammate input" [fin], Google's Approvals [google-approvals] |

No product read messages everyone. Slack advises to batch notifications [slack], and Notion added a permission to answer only in the thread
that triggered the agent after its alpha posted into general channels [notion-security-blog]. No product was found whose shared agent reports
*through* each person's private assistant.

### Whom it asks, and what happens without an answer

| | Who is asked | No answer |
| --- | --- | --- |
| Intercom Fin [fin] | Everyone, a team or one person, per topic | A setting: send it unreviewed, hand it over, or wait |
| Copilot Studio [cs-rfi] | Named addresses; the first answer counts | Pending steps end after 30 days [pa-limits] |
| Agentforce sales mail (extract) [sf-sdr] | The owner of the record, and agent managers | Cancelled after 14 days, in an older setting |
| GitHub environments [gh-env] | Up to six people or teams; one is enough | At most 30 days [gh-limits] |
| Google Workspace [google-approvals] | The agent's manager; only the card's buttons approve | Not documented |
| OpenClaw [claw-approvals] | A list of approvers; the first answer wins and the others see it | Denied after 30 minutes |
| OpenBot [openbot-approvals] | The person the run is for; the run skips the step and finishes the rest | Not documented |

- **None of the frameworks keeps the model loop in memory while it waits**: LangGraph [langgraph], the OpenAI Agents SDK [openai-hitl], Claude
  Managed Agents [cma] and Microsoft Agent Framework [maf] end or suspend the run and continue from stored state.
- **An approval is for the exact call**: load it from the server, check that this person may decide it, use it once, ask again when the
  arguments change [openai-guard]. OpenClaw's advisories show each mistake: changed arguments [claw-ghsa-args], a display that hid the command
  [claw-ghsa-display], the agent switching its own approvals off [claw-ghsa-off].
- **With whose rights an approved action runs is documented nowhere**, and neither is a reminder for a question nobody answers.
- **People stop reading.** Anthropic, about its own coding product: users approved 93 percent of the prompts [auto-mode]; in its paid test
  13.6 percent noticed a planted dangerous command, about 5 percent after 50 prompts [auto-default]. No study of approvals in business
  applications was found.
- **The AG-UI protocol does not help here.** Its interrupts have an expiry and no field for who may answer [agui], and no page about background
  runs or threads of several people was found.

## What Elarion has, and what is missing

| Needed | Elarion today | Missing |
| --- | --- | --- |
| A principal of its own | A [service account](../capabilities/app-passwords.mdx) has a name, roles and a switch to disable it; `ICurrentUser.IsServiceAccount()` | It signs in only with an app password, and only the HTTP schemes build its principal; nothing public builds one for a job. Nobody is named as responsible for it. |
| Hard limits | The agent's tool selection, `OperationTransports.Agent`, the operation's permission at the way in, the [permission ceiling](../concepts/authorization.mdx) | Nothing. An agent whose role lacks `invoices.send` cannot send. |
| Being woken | [Integration events](../capabilities/events/consuming-events.mdx), [schedules](../capabilities/schedules-and-timers.mdx), [received webhooks](../capabilities/receiving-webhooks.mdx), and a [job](../capabilities/jobs.mdx) with a key and `WhenWaiting.Merge`, which turns a burst into one run | A consumer cannot see who caused an event: `IEventContext` has a correlation id and a message id, and no principal and no run. |
| Running without a person | The seam `IAgentRuntime`, the tool invoker and the session store | A turn belongs to a request: `AgentRuns` cancels it when its reader leaves before it ends or parks. |
| Asking | Approvals, decisions and questions as interrupts; [workflows](../capabilities/workflows.mdx) wait for a signal for days and hold nothing | An interrupt lives in one node's memory for ten minutes and only the session's owner answers it. A workflow's signal lasts, and names nobody: no list says what waits for me. |
| Showing what it did | The [audit trail](../concepts/auditing.mdx) by resource and by user, with the agent session of a call in its details | A record of runs: what woke it, what it did, what it cost, and that it found nothing to do. |
| Reaching a person | [Client events](../capabilities/events/client-events.mdx), [web push](../capabilities/web-push.mdx), [mail](../capabilities/mail.mdx) | Nothing. |
| Instructions people edit | [Settings](../capabilities/operating-settings.mdx) with a page, a version check and an audit record per change | Putting an older text back. An agent's instructions are code today. |

## Proposal

Everything in this section is **inferred**, and is meant to be argued with. The first slice is drafted as
[ADR-0328](../decisions/0328-an-independent-agent-acts-as-itself.md) and [spec 0167](../../specs/0167-independent-agents.md). They differ in four
points: the account is an ordinary service account and no kind of its own, an administrator and not code says which agents there are, the rights of an agent decide what wakes it, the instructions are no setting, and an agent's own work is recognised by a trace and not by a mark on the event.

**Two kinds, not one with a switch.** The *assistant* that exists acts for the signed-in user, in private. The new kind acts for the
organisation, under its own name, and its work is visible to a role. Neither turns into the other.

1. **It has a principal of its own**: a service account of a kind of its own, never a row among the people. Its id is the user id on the
   records it writes and in the audit trail. A person or role is named as responsible, gets its failures and its unanswered questions, and
   lends it nothing.
2. **The developer sets the walls, and an administrator writes the instructions inside them.** Code declares the agent, its tools and what may
   wake it; the host grants its role; the text of the instructions is a setting. A text can make the agent worse, and never more powerful.
3. **It wakes through a job.** Event or schedule, then a filter in code, then a job keyed by the record, then a run. It starts turned off.
4. **An event says which run caused it.** The agent is not woken by its own run, and a chain through several agents ends at a depth. A cap of
   runs per day and of tokens per run stands behind that.
5. **A run ends with one of three things**: it did something, it has a request, or there was nothing to do. A run cut off by a crash is shown
   as interrupted and not repeated by itself, because a second run of a model does not make the same calls.
6. **A request to people is a row**: the question or the exact command with its arguments, what it is based on, the audience (a person, a role,
   the holders of a permission), and the time it ends. The first valid answer counts and the others see it settled. Without an answer it
   expires, and nothing happens.
7. **An approved command runs as the person who approved it**, and the record names the agent as the one who proposed it. That is what the
   assistant's approvals do now ([ADR-0207](../decisions/0207-an-agent-runs-the-application-s-operations-for-the-signed-in-user.md)). The agent
   never needs the permission, and somebody who may not send cannot approve sending.
8. **People meet it in three places**: the record ("draft by *Inbox agent*"), a page of the agents with their runs, and one list "needs you".
   Client events, push or mail announce only the last.
9. **The assistant reads those, the agent does not talk to it.** Runs and requests are operations, so a user's assistant with these tools
   answers "what happened today?" with that user's rights. The agents need no line to each assistant.

**The request to people is a block of its own**, because a workflow that waits for an approval lacks the same thing. The closest blocks are the
workflow's signal, which has no audience, the interrupt, which has no life beyond its turn, and the client command, which belongs to one
principal and is carried out by a client. A new battery needs two applications or the maintainer's word
([ADR-0307](../decisions/0307-no-promise-before-1-0-and-one-way-in-for-a-battery.md)).

**A first slice without requests is useful**: the principal, the wake through a job, drafts through the application's own operations, the page of
runs, the caps and the loop guard. "It writes drafts, people send them" needs no approval at all, since the draft waits where people work.

### Open questions

- Does an agent per person belong here too (it acts on its own, for one person, with that person's rights cut down)? OpenBot and the dots are
  that kind. It needs a person's rights at a time when the person is not signed in: the principal directory knows roles and claims,
  and nothing builds a principal from it.
- What does the agent keep between runs? Notes that a later run reads carry the text of one stranger's mail into the next case.
- What may an agent read when a stranger wakes it? The draft can carry out whatever it read.
- With tenants: one agent per tenant with that tenant's rows, or one for all? The first follows from how jobs run.

## Not verified

- How specialist dots are set up, approved and audited: only the announcement is public.
- OpenBot's server is not public, so its behaviour is as documented. OpenClaw was read in its documentation; of the advisories cited, the text of
  the heartbeat's and of the switched-off approvals was read, the two others by title.
- ServiceNow's loop numbers, and every page of help.salesforce.com, which does not render for automated reading.
- The help center of Asana did not render; the row above rests on a vendor article.

## Sources

- [dots]: https://openai.com/index/introducing-dots/
- [dots-controls]: https://learn.chatgpt.com/docs/dots/controls
- [dots-start]: https://help.openai.com/en/articles/20001530-getting-started-with-your-dot
- [openbot-routines]: https://github.com/CopilotKit/OpenBot/blob/12fa907cd17585e5a8a423872c575a865d7f08f4/docs/routines.md (OpenDots itself is no longer
  maintained and points to OpenBot: https://github.com/CopilotKit/OpenDots/blob/2f2884dfddc668e0496c0dc22707843fbc6292e7/README.md)
- [openbot-proactivity]: https://github.com/CopilotKit/OpenBot/blob/12fa907cd17585e5a8a423872c575a865d7f08f4/docs/proactivity.md
- [openbot-schedules]: https://github.com/CopilotKit/OpenBot/blob/12fa907cd17585e5a8a423872c575a865d7f08f4/api/openapi/schedules.yaml
- [openbot-approvals]: https://github.com/CopilotKit/OpenBot/blob/12fa907cd17585e5a8a423872c575a865d7f08f4/docs/approvals.md
- [claw-cron]: https://github.com/openclaw/openclaw/blob/2b563607dc0be8e2c065d1ee422fe7d6f4e25edb/docs/automation/cron-jobs/how-it-works.md
- [claw-heartbeat]: https://github.com/openclaw/openclaw/blob/2b563607dc0be8e2c065d1ee422fe7d6f4e25edb/docs/gateway/heartbeat.md
- [claw-heartbeat-old]: https://github.com/openclaw/openclaw/blob/v2026.2.6/docs/gateway/heartbeat.md
- [claw-approvals]: https://github.com/openclaw/openclaw/blob/2b563607dc0be8e2c065d1ee422fe7d6f4e25edb/docs/tools/exec-approvals.md
- [claw-ghsa-heartbeat]: https://github.com/openclaw/openclaw/security/advisories/GHSA-g5cg-8x5w-7jpm
- [claw-ghsa-args]: https://github.com/openclaw/openclaw/security/advisories/GHSA-74gc-hg2m-79p9
- [claw-ghsa-display]: https://github.com/openclaw/openclaw/security/advisories/GHSA-xww8-gqvh-92x9
- [claw-ghsa-off]: https://github.com/openclaw/openclaw/security/advisories/GHSA-v3qc-wrwx-j3pw
- [nano-tasks]: https://github.com/nanocoai/nanoclaw/blob/9346ff88ec7d4f8ba5b386daf49cc9c842bcb3a0/docs/scheduled-tasks.md
- [entra-plan]: https://learn.microsoft.com/en-us/entra/agent-id/how-to-plan-agent-identity-architecture
- [entra-users]: https://learn.microsoft.com/en-us/entra/agent-id/agent-users
- [entra-sponsor]: https://learn.microsoft.com/en-us/entra/agent-id/agent-owners-sponsors-managers
- [cs-triggers]: https://learn.microsoft.com/en-us/microsoft-copilot-studio/authoring-triggers-about
- [cs-newtrigger]: https://learn.microsoft.com/en-us/microsoft-copilot-studio/agents-experience/authoring-add-event-trigger
- [cs-autonomous]: https://learn.microsoft.com/en-us/microsoft-copilot-studio/guidance/autonomous-agents
- [cs-rfi]: https://learn.microsoft.com/en-us/microsoft-copilot-studio/flows-request-for-information
- [pa-limits]: https://learn.microsoft.com/en-us/power-automate/limits-and-config
- [sf-actions]: https://developer.salesforce.com/docs/platform/isvforce/guide/secure-agentforce-actions.html
- [sf-trust]: https://architect.salesforce.com/docs/architect/well-architected/guide/agentic-enterprise-trust.html
- [sf-headless]: https://architect.salesforce.com/docs/architect/fundamentals/guide/architecting-with-headless-toolkit
- [sf-agentuser]: https://help.salesforce.com/s/articleView?language=en_US&id=ai.agent_user.htm&type=5
- [sf-activate]: https://help.salesforce.com/s/articleView?id=ai.copilot_setup_activate_deactivate.htm&language=en_US&type=5
- [sf-sdr]: https://help.salesforce.com/s/articleView?id=sales.sales_agent_sdr_work_with.htm&language=en_US&type=5
- [snow-user]: https://www.servicenow.com/docs/r/_yCRwrQYX6H0b46tCsDNZA/QldBGdiAHP~SIHA17XzjVw
- [snow-mask]: https://www.servicenow.com/docs/access?context=define-sec-controls-aia&version=brazil&pubname=brazil-intelligent-experiences&ft:locale=en-US
- [snow-loops]: https://www.servicenow.com/community/servicenow-otto-articles/servicenow-ai-agents-build-operations-amp-governance-guide/ta-p/3569932
- [google-agents]: https://support.google.com/workspace-studio/answer/18991145?hl=en
- [google-approvals]: https://support.google.com/workspace-studio/answer/18992966?hl=en
- [google-flows]: https://knowledge.workspace.google.com/admin/studio/require-user-approval-for-external-studio-flows
- [linear-interaction]: https://linear.app/developers/agent-interaction
- [linear-automations]: https://linear.app/docs/automations
- [gh-automations]: https://docs.github.com/en/copilot/concepts/agent-capabilities/agent-powered-workflows-and-operations/about-automations
- [gh-rationale]: https://docs.github.com/en/copilot/concepts/agent-capabilities/agent-powered-workflows-and-operations/about-automation-rationale-and-approvals
- [gh-manage]: https://docs.github.com/en/copilot/how-tos/copilot-on-github/use-copilot-agents/manage-and-track-agents
- [gh-env]: https://docs.github.com/en/actions/reference/workflows-and-actions/deployments-and-environments
- [gh-limits]: https://docs.github.com/en/actions/reference/limits
- [ghaw-outputs]: https://github.github.com/gh-aw/reference/safe-outputs/
- [ghaw-limits]: https://github.github.com/gh-aw/reference/rate-limiting-controls/
- [notion-agents]: https://www.notion.com/help/custom-agents
- [notion-security]: https://www.notion.com/help/custom-agents-security-features
- [notion-security-blog]: https://www.notion.com/blog/how-we-built-security-into-custom-agents
- [notion-mail]: https://www.notion.com/help/connect-mail-to-custom-agents
- [jira-coding]: https://support.atlassian.com/jira-software-cloud/docs/work-with-jira-coding-agent-in-automations/
- [asana]: https://asana.com/inside-asana/ai-agents-built-for-teams-context-transparency
- [slack]: https://docs.slack.dev/concepts/agent-design
- [fin]: https://www.intercom.com/help/en/articles/16198358-ask-a-teammate-for-help-with-fin-s-replies-human-in-the-loop
- [langgraph]: https://docs.langchain.com/oss/python/langgraph/interrupts
- [openai-hitl]: https://openai.github.io/openai-agents-python/human_in_the_loop/
- [openai-guard]: https://developers.openai.com/api/docs/guides/agents/guardrails-approvals
- [cma]: https://platform.claude.com/docs/en/managed-agents/permission-policies
- [maf]: https://learn.microsoft.com/en-us/agent-framework/agents/tools/tool-approval
- [agui]: https://docs.ag-ui.com/concepts/interrupts
- [agui-docs]: https://docs.ag-ui.com/llms-full.txt (the whole documentation in one file, searched for schedules, wake-ups and webhooks)
- [mcp-events]: https://modelcontextprotocol.io/seps/3415-events-extension
- [mcp-events-pr]: https://github.com/modelcontextprotocol/modelcontextprotocol/pull/3415
- [mcp-events-csharp]: https://github.com/modelcontextprotocol/csharp-sdk/issues/2038
- [meta]: https://ai.meta.com/blog/practical-ai-agent-security/
- [patterns]: https://arxiv.org/abs/2506.08837
- [auto-mode]: https://www.anthropic.com/engineering/claude-code-auto-mode
- [auto-default]: https://claude.com/resources/articles/auto-mode-default-in-claude-code
