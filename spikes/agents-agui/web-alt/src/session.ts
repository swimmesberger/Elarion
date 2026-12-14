import { HttpAgent } from "@ag-ui/client";

export const headers = { "X-Spike-User": "ed" };

export async function sessionAgent(): Promise<HttpAgent> {
  const response = await fetch("/rpc/agents.sessions.create", {
    method: "POST",
    headers: { ...headers, "content-type": "application/json" },
    body: JSON.stringify({ agent: "assistant" }),
  });
  const { id } = (await response.json()) as { id: string };
  return new HttpAgent({ url: "/agui", headers, threadId: id });
}
