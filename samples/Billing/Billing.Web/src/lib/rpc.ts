import {createElarionEventsClient} from "@/generated/events-client"
import {createRpcApi, rpcPrefix} from "@/generated/rpc-client"

// The API base URL is injected by the Aspire app host (VITE_API_URL); falls back to the API's https launch
// profile for a standalone `npm run dev`. No token resolver here: in Development the host stamps a dev principal,
// so the endpoints are callable without an issuer. In production you would pass
// `headers: () => ({ Authorization: \`Bearer ${getAccessToken()}\` })`.
const baseUrl = import.meta.env.VITE_API_URL ?? "https://localhost:7100"

// Each operation has its own URL under the prefix the host maps the operations at (rpcPrefix, "/rpc"), so
// clients.create is called at `${rpcUrl}/clients.create`.
export const rpcUrl = `${baseUrl.replace(/\/$/, "")}${rpcPrefix}`

// The host's client-event stream (`app.MapElarionClientEvents("/events")`). Handed to the shell, it lets the Jobs page
// follow `jobs.changed`: a job's state and progress show without a refresh. One connection serves every subscription.
export const eventsUrl = `${baseUrl.replace(/\/$/, "")}/events`
export const events = createElarionEventsClient({url: eventsUrl})

/**
 * The application's own client, for the shell: the capability snapshot (`rpc.elarion.session(...)`). No module calls
 * it: each module's UI package calls its own operations through its own client, over the shell's transport (ADR-0214).
 */
export const rpc = createRpcApi({url: rpcUrl})
