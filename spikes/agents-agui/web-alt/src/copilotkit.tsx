import type { HttpAgent } from "@ag-ui/client";
import { CopilotChat, CopilotKitProvider, useInterrupt } from "@copilotkit/react-core/v2";
import "@copilotkit/react-core/v2/styles.css";
import { useEffect, useState } from "react";
import { createRoot } from "react-dom/client";
import { sessionAgent } from "./session";

// CopilotKit used as a client only: no CopilotKit runtime, the AG-UI agent is handed to the provider directly.
function Approvals() {
  useInterrupt({
    render: ({ interrupts, resolve, cancel }) => (
      <div data-testid="ck-interrupt">
        {interrupts.map((i) => (
          <div key={i.id}>
            <b>{i.message}</b> <code>{JSON.stringify((i.metadata as Record<string, unknown>)?.["elarion:arguments"])}</code>{" "}
            <button onClick={() => void resolve({ approved: true }, i.id)}>Approve</button>{" "}
            <button onClick={() => void cancel(i.id)}>Cancel</button>
          </div>
        ))}
      </div>
    ),
  });
  return null;
}

function App() {
  const [agent, setAgent] = useState<HttpAgent | null>(null);
  useEffect(() => void sessionAgent().then(setAgent), []);
  if (!agent) return <p>opening a session</p>;
  return (
    <CopilotKitProvider selfManagedAgents={{ default: agent }}>
      <Approvals />
      <div style={{ height: "90vh" }}><CopilotChat threadId={agent.threadId} /></div>
    </CopilotKitProvider>
  );
}

createRoot(document.getElementById("root")!).render(<App />);
