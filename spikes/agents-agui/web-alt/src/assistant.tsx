import type { HttpAgent } from "@ag-ui/client";
import { AssistantRuntimeProvider, ComposerPrimitive, MessagePrimitive, ThreadPrimitive } from "@assistant-ui/react";
import { useAgUiInterrupts, useAgUiRuntime, useAgUiSubmitInterruptResponses } from "@assistant-ui/react-ag-ui";
import { useEffect, useState } from "react";
import { createRoot } from "react-dom/client";
import { sessionAgent } from "./session";

// assistant-ui's AG-UI runtime with its unstyled primitives.
function Interrupts() {
  const interrupts = useAgUiInterrupts();
  const submit = useAgUiSubmitInterruptResponses();
  if (interrupts.length === 0) return null;
  return (
    <div data-testid="aui-interrupt">
      {interrupts.map((i) => <div key={i.id}>{i.message} ({i.reason})</div>)}
      <button onClick={() => void submit(interrupts.map((i) => ({ interruptId: i.id, status: "resolved", payload: { approved: true } })))}>
        Approve all
      </button>
    </div>
  );
}

function Message() {
  return (
    <MessagePrimitive.Root>
      <MessagePrimitive.Parts />
    </MessagePrimitive.Root>
  );
}

function Chat({ agent }: { agent: HttpAgent }) {
  const runtime = useAgUiRuntime({ agent });
  return (
    <AssistantRuntimeProvider runtime={runtime}>
      <ThreadPrimitive.Root>
        <ThreadPrimitive.Messages components={{ UserMessage: Message, AssistantMessage: Message }} />
        <Interrupts />
        <ComposerPrimitive.Root>
          <ComposerPrimitive.Input aria-label="message" />
          <ComposerPrimitive.Send>Send</ComposerPrimitive.Send>
        </ComposerPrimitive.Root>
      </ThreadPrimitive.Root>
    </AssistantRuntimeProvider>
  );
}

function App() {
  const [agent, setAgent] = useState<HttpAgent | null>(null);
  useEffect(() => void sessionAgent().then(setAgent), []);
  return agent ? <Chat agent={agent} /> : <p>opening a session</p>;
}

createRoot(document.getElementById("root")!).render(<App />);
