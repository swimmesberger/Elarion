import { HttpAgent, type Interrupt, type Message, type ResumeEntry } from "@ag-ui/client";
import { StrictMode, useMemo, useState } from "react";
import { createRoot } from "react-dom/client";

// The spike's page: Elarion's agent turn through @ag-ui/client with hand-written components. Streamed text, tool calls,
// approvals and decisions as interrupts (POST /agui), and questions from the runtime's ask_user (POST /agui/questions).

const user = "ed";
const headers = { "X-Spike-User": user };

async function createSession(): Promise<string> {
  const response = await fetch("/rpc/agents.sessions.create", {
    method: "POST",
    headers: { ...headers, "content-type": "application/json" },
    body: JSON.stringify({ agent: "assistant" }),
  });
  return (await response.json()).id as string;
}

type Field = { type?: string; title?: string; enum?: string[]; examples?: string[] };

function InterruptForm({ interrupt, onAnswer }: { interrupt: Interrupt; onAnswer: (entry: ResumeEntry) => void }) {
  const schema = (interrupt.responseSchema ?? {}) as { properties?: Record<string, Field> };
  const [values, setValues] = useState<Record<string, unknown>>({});
  if (interrupt.reason === "tool_call") {
    const meta = (interrupt.metadata ?? {}) as Record<string, unknown>;
    return (
      <div className="interrupt" data-testid="approval">
        <b>{interrupt.message}</b> <code>{JSON.stringify(meta["elarion:arguments"])}</code>{" "}
        <button onClick={() => onAnswer({ interruptId: interrupt.id, status: "resolved", payload: { approved: true } })}>
          Approve
        </button>{" "}
        <button
          onClick={() =>
            onAnswer({ interruptId: interrupt.id, status: "resolved", payload: { approved: false, reason: "No." } })
          }
        >
          Decline
        </button>
      </div>
    );
  }
  // input_required, elarion:decision, and any other reason: a form from responseSchema (AG-UI's "render from message,
  // responseSchema and metadata" for reasons a client does not know).
  return (
    <div className="interrupt" data-testid="form">
      <b>{interrupt.message}</b> <small>({interrupt.reason})</small>
      {Object.entries(schema.properties ?? {}).map(([name, field]) => (
        <label key={name} style={{ display: "block" }}>
          {field.title ?? name}{" "}
          {field.type === "boolean" ? (
            <input type="checkbox" onChange={(e) => setValues({ ...values, [name]: e.target.checked })} />
          ) : field.enum ? (
            <select defaultValue="" onChange={(e) => setValues({ ...values, [name]: e.target.value })}>
              <option value="" disabled>choose</option>
              {field.enum.map((option) => <option key={option}>{option}</option>)}
            </select>
          ) : (
            <input
              list={`${name}-examples`}
              aria-label={name}
              onChange={(e) => setValues({ ...values, [name]: e.target.value })}
            />
          )}
          {field.examples && (
            <datalist id={`${name}-examples`}>{field.examples.map((o) => <option key={o} value={o} />)}</datalist>
          )}
        </label>
      ))}
      <button onClick={() => onAnswer({ interruptId: interrupt.id, status: "resolved", payload: values })}>Send</button>{" "}
      <button onClick={() => onAnswer({ interruptId: interrupt.id, status: "cancelled" })}>Dismiss</button>
    </div>
  );
}

function Chat({ url, title, forwardedProps }: { url: string; title: string; forwardedProps?: Record<string, unknown> }) {
  const [agent, setAgent] = useState<HttpAgent | null>(null);
  const [messages, setMessages] = useState<Message[]>([]);
  const [interrupts, setInterrupts] = useState<Interrupt[]>([]);
  const [answers, setAnswers] = useState<ResumeEntry[]>([]);
  const [error, setError] = useState<string | null>(null);
  const [text, setText] = useState("");
  const [busy, setBusy] = useState(false);

  async function start() {
    const threadId = url === "/agui" ? await createSession() : `q-${crypto.randomUUID()}`;
    setAgent(new HttpAgent({ url, headers, threadId }));
  }

  async function run(a: HttpAgent, resume?: ResumeEntry[]) {
    setBusy(true);
    setError(null);
    setInterrupts([]);
    try {
      await a.runAgent(
        { forwardedProps, ...(resume ? { resume } : {}) },
        {
          onMessagesChanged: ({ messages }) => setMessages([...messages]),
          onRunFinishedEvent: ({ event }) => {
            const outcome = (event as { outcome?: { type: string; interrupts?: Interrupt[] } }).outcome;
            setInterrupts(outcome?.type === "interrupt" ? (outcome.interrupts ?? []) : []);
          },
          onRunErrorEvent: ({ event }) => setError(`${event.code}: ${event.message}`),
        },
      );
    } catch (e) {
      setError(String(e));
    } finally {
      setBusy(false);
    }
  }

  function send() {
    if (!agent) return;
    agent.addMessage({ id: crypto.randomUUID(), role: "user", content: text });
    setText("");
    void run(agent);
  }

  // AG-UI: one resume answers every open interrupt, so answers are collected until all are given.
  function answer(entry: ResumeEntry) {
    const next = [...answers.filter((a) => a.interruptId !== entry.interruptId), entry];
    if (interrupts.every((i) => next.some((a) => a.interruptId === i.id))) {
      setAnswers([]);
      void run(agent!, next);
    } else setAnswers(next);
  }

  const open = useMemo(() => interrupts.filter((i) => !answers.some((a) => a.interruptId === i.id)), [interrupts, answers]);

  return (
    <section style={{ border: "1px solid #ccc", padding: 8, margin: 8 }}>
      <h3>{title}</h3>
      {!agent ? (
        <button onClick={() => void start()}>Start</button>
      ) : (
        <>
          <ul data-testid="messages">
            {messages.map((m) => (
              <li key={m.id}>
                <b>{m.role}</b>: {typeof m.content === "string" ? m.content : JSON.stringify(m.content)}
                {"toolCalls" in m && m.toolCalls?.map((c) => (
                  <div key={c.id}>tool call <code>{c.function.name}({c.function.arguments})</code></div>
                ))}
              </li>
            ))}
          </ul>
          {open.map((i) => <InterruptForm key={i.id} interrupt={i} onAnswer={answer} />)}
          {error && <p style={{ color: "crimson" }} data-testid="error">{error}</p>}
          <input aria-label="message" value={text} onChange={(e) => setText(e.target.value)} style={{ width: "60%" }} />
          <button disabled={busy} onClick={send}>Send</button>
        </>
      )}
    </section>
  );
}

createRoot(document.getElementById("root")!).render(
  <StrictMode>
    <Chat url="/agui" title="Agent (approvals, decisions)" />
    <Chat url="/agui/questions" title="Questions (ask_user)" />
    <Chat url="/agui/questions" title="Form questions (ask_user, form variant)" forwardedProps={{ form: true }} />
  </StrictMode>,
);
