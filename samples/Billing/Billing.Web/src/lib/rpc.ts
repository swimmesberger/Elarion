import {createElarionEvents} from "@/generated/events-client"
import {createRpcApi, rpcPrefix} from "@/generated/rpc-client"
import {updates} from "@/lib/updates"

// The API base URL is injected by the Aspire app host (VITE_API_URL); falls back to the API's https launch
// profile for a standalone `npm run dev`. No token resolver here: in Development the host stamps a dev principal,
// so the endpoints are callable without an issuer. In production you would pass the same
// `headers: () => ({ Authorization: \`Bearer ${getAccessToken()}\` })` to the operation client, the events client
// and the shell's transport: the events client reads its stream with fetch, so the token goes along there too.
const baseUrl = import.meta.env.VITE_API_URL ?? "https://localhost:7100"

// Each operation has its own URL under the prefix the host maps the operations at (rpcPrefix, "/rpc"), so
// clients.create is called at `${rpcUrl}/clients.create`.
export const rpcUrl = `${baseUrl.replace(/\/$/, "")}${rpcPrefix}`

// The host's client-event stream (`app.MapElarionClientEvents("/events")`). Handed to the shell as it is, it lets the
// Jobs page follow `jobs.changed`: a job's state and progress show without a refresh. The application's own pages
// subscribe through it too (`events.jobs.changed.subscribe(...)`). One connection serves every subscription.
export const events = createElarionEvents({
  url: `${baseUrl.replace(/\/$/, "")}/events`,
  onServerBuild: updates.serverBuild,
})

/**
 * The application's own client, for the shell: the capability snapshot (`rpc.elarion.session(...)`). No module calls
 * it: each module's UI package calls its own operations through its own client, over the shell's transport (ADR-0214).
 */
export const rpc = createRpcApi({url: rpcUrl, onServerBuild: updates.serverBuild})
