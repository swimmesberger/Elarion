// Action gating from a method's requirements: `canCall` of @swimmesberger/elarion-contributions over the client's
// `rpcMethodInfo`. A UX projection, never security: the server authorizes every call.
import {canCall, type CallDecision, type CallerReader} from "@swimmesberger/elarion-contributions"
import type {ElarionClient, MethodMap, MethodName} from "./client.js"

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
 * A source of client events (ADR-0043): the generated `ElarionEventsClient` satisfies it. Client events are
 * at-most-once hints that something changed; a list queries again when one it names arrives, and after every
 * reconnect, when it may have missed some.
 */
export interface ClientEventSource {
  subscribe(topic: string, handler: (payload: unknown) => void): () => void
  onConnected?(handler: () => void): () => void
}
