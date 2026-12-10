// useCanCall: action gating from a method's requirements against the shell's capability snapshot.
import type {CallDecision} from "@swimmesberger/elarion-contributions"
import type {ElarionClient, MethodMap, MethodName} from "../client.js"
import {decideCall} from "../gating.js"
import {useShell} from "./shell.js"

/** Whether the caller may call `method` (with `params`, for a member-scoped permission). A UX projection. */
export function useCanCall<M extends MethodMap<M>>(client: ElarionClient<M>, method: MethodName<M>, params?: unknown): CallDecision {
  return decideCall(client, method, useShell().capabilities, params)
}
