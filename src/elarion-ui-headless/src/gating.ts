// Action gating from a method's requirements: `canCall` of @swimmesberger/elarion-contributions over the client's
// `rpcMethodInfo`. A UX projection, never security: the server authorizes every call.
import {canCall, type CallDecision, type CallerReader} from "@swimmesberger/elarion-contributions"
import type {ElarionClient, MethodMap, MethodName} from "./client.js"
import type {Labels} from "./labels.js"

/**
 * Whether the caller may call `method`. A method the client has no requirements for is allowed, so a client bound
 * without `methodInfo` gates nothing.
 */
export function decideCall<M extends MethodMap<M>>(
  client: ElarionClient<M>,
  method: MethodName<M>,
  caller: CallerReader,
  params?: unknown
): CallDecision {
  const info = client.methodInfo?.[method]
  if (info === undefined) return {allowed: true, serverChecks: false}
  return canCall(info, caller, params === undefined ? {} : {params})
}

/**
 * Why a call is refused, for the person; undefined when it is allowed. A missing permission or role is named by the label
 * `permission.{name}` or `role.{name}`, else by its own name.
 */
export function refusalText(labels: Labels, decision: CallDecision): string | undefined {
  if (decision.allowed) return undefined
  switch (decision.reason) {
    case "unauthenticated":
      return labels.t("elarion.refusal.unauthenticated")
    case "permission":
    case "role": {
      const key = `${decision.reason}.${decision.missing}`
      return labels.t(`elarion.refusal.${decision.reason}`, {name: labels.has(key) ? labels.t(key) : decision.missing})
    }
    case "params":
      return labels.t("elarion.error.forbidden.description")
  }
}

/**
 * A source of client events (ADR-0043): the generated `ElarionEventsClient` satisfies it. Client events are
 * at-most-once hints that something changed; a list queries again when one it names arrives, and after every
 * reconnect, when it may have missed some.
 */
export interface ClientEventSource {
  subscribe(topic: string, handler: (payload: unknown) => void): () => void
  onConnected?(handler: () => void): () => void
}

/**
 * Client events as an application has them: what the generated `createElarionEvents(...)` returns (its client under
 * `$client`), or the client itself (`createElarionEventsClient(...)`, or any {@link ClientEventSource}).
 */
export type ClientEvents = ClientEventSource | { readonly $client: ClientEventSource }

/** The {@link ClientEventSource} of `events`: the client under `$client`, or `events` itself. */
export function clientEventSource(events: ClientEvents): ClientEventSource {
  return "$client" in events ? events.$client : events
}
