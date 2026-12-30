# Inbox — an independent agent that drafts the answers

A shared inbox of a team. A mail arrives, an agent reads it and writes a draft, and a person reads the draft and sends it. The agent is a
service account an administrator makes on a page while the application runs, with instructions they can change at any time
([ADR-0328](../../docs/decisions/0328-an-independent-agent-acts-as-itself.md)). The application names no agent.

```
Inbox.Api     [AppModule("Mails")]   mails.receive, mails.list, mails.get, drafts.write, drafts.send, one occasion
              ScriptedAgentRuntime   stands for the model, so the sample runs without one
Inbox.Web     Vite + React           the mails, and the packages' pages for the accounts, the agents and the audit trail
Inbox.Tests                          sets an agent up and lets a mail arrive, against PostgreSQL
```

What makes an application with mails and drafts ready for agents:

- **One occasion**, `mails.arrived`, declared in [`Program.cs`](Inbox.Api/Program.cs) with the permission to read a mail. An agent whose
  account holds it hears of mails.
- **One consumer** of the event the application publishes anyway, `AnnounceMail` in [`ReceiveMail.cs`](Inbox.Api/Modules/Mails/ReceiveMail.cs).
  Its text names the mail and quotes nothing of it, because a stranger wrote it.
- **One line at the operation that sends.** `drafts.send` leaves agents out, so none can send, also when its account holds the permission.
- **Two lines for the pages**, in [`ElarionAssembly.cs`](Inbox.Api/ElarionAssembly.cs) and [`app.tsx`](Inbox.Web/src/app.tsx).

## Run it

It needs the .NET SDK, Node and a container runtime. At the root of the repository:

```bash
docker run -d --name inbox-db -e POSTGRES_PASSWORD=inbox -e POSTGRES_DB=inbox -p 5442:5432 postgres:17-alpine
```

```bash
npm ci && npm run build
```

```bash
dotnet run --project samples/Inbox/Inbox.Api
```

Open <http://localhost:5240>. Every request runs as a fixed administrator.

1. Under **Agents** choose **New agent**. Name the account, and give it `mails.get`, `mails.list` and `drafts.write`.
2. On the account's page follow **What it does as an agent**, write instructions, and turn it on.
3. Under **Mails** let a mail arrive. After a moment it has a draft, whose author is the agent.
4. The agent's page has the task: what woke it, what it called and what it says it did. The audit trail has the draft it wrote.

Take `drafts.write` away from the account, let another mail arrive, and see that the task ends without a change.

## With a model

The script writes the same answer to every mail and reads no instructions. For a model, reference `Elarion.Agents.Copilot` in
`Inbox.Api.csproj`, remove the registration of `ScriptedAgentRuntime` in `Program.cs`, set `Agents:ModelEndpoint:BaseUrl`, and name the model
with `.Model("…")` beside `.Module("Mails")` when the endpoint does not choose one. The build then downloads the runtime, which is large. See
[the agent runtime](../../docs/capabilities/agents.mdx).

## Change it

The web app's client is generated from `rpc-schema.json`, which is committed. When an operation's shape changes, write it again from the
built host:

```bash
dotnet run --project src/Elarion.AspNetCore.SchemaGeneration.Tool -- --assembly samples/Inbox/Inbox.Api/bin/Debug/net11.0/Inbox.Api.dll --output samples/Inbox/rpc-schema.json
```

```bash
dotnet test --project samples/Inbox/Inbox.Tests
```
