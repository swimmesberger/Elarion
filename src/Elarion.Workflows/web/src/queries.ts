// What the pages read: every read is a query under the key `[method, params]`, which the generated invalidations of a change
// name. A page never polls. It reads again after a change it makes, when the module's client event says that a run changed,
// after a reconnect, since an event may have been lost, and when the operator asks.
import {useQuery, useQueryClient} from "@tanstack/react-query"
import {useCanCall, useFollow} from "@swimmesberger/elarion-ui-headless/react"
import type {RpcEventPayload} from "./generated/events-client.js"
import {useWorkflowsClient} from "./generated/module-client.js"
import {rpcEventPayloadSchemas} from "./generated/rpc-schemas.js"
import type {Workflow, WorkflowList} from "./types.js"

/** The module's client event: a run or one of its steps changed. */
export const WORKFLOWS_CHANGED = "workflows.changed"

type Changed = RpcEventPayload<typeof WORKFLOWS_CHANGED>

/** The application's workflows, with their signals, the numbers of their runs and how long ended runs are kept. */
export function useWorkflows() {
  const client = useWorkflowsClient()
  return useQuery({
    queryKey: ["workflows.list", {}],
    queryFn: ({signal}) => client.call("workflows.list", {}, {signal}),
    enabled: useCanCall(client, "workflows.list").allowed,
  })
}

/** The workflow a run was stored under, by its name or a former one. */
export function workflowOf(list: WorkflowList | undefined, name: string): Workflow | undefined {
  return list?.workflows.find((workflow) => workflow.name === name || workflow.formerNames.includes(name))
}

/** One run with its steps. */
export function useRun(id: string) {
  const client = useWorkflowsClient()
  return useQuery({
    queryKey: ["workflows.runs.get", {id}],
    queryFn: ({signal}) => client.call("workflows.runs.get", {id}, {signal}),
  })
}

/** Keeps the open run current: any event of it reads it again. */
export function useFollowRun(id: string): void {
  useFollowing(["workflows.runs.get", {id}], ({runId}) => runId === id)
}

/** Keeps the list of runs current: a step can change what a run waits for. */
export function useFollowRuns(): void {
  useFollowing(["workflows.runs.list"])
}

/** Keeps the numbers of the runs current: only a change of a run itself changes them, not one of its steps. */
export function useFollowWorkflows(): void {
  useFollowing(["workflows.list"], ({runState}) => runState !== null && runState !== undefined)
}

function useFollowing(queryKey: readonly unknown[], concerns?: (change: Changed) => boolean): void {
  const queryClient = useQueryClient()
  useFollow<Changed>(WORKFLOWS_CHANGED, {
    schema: rpcEventPayloadSchemas[WORKFLOWS_CHANGED],
    // The topic's permission is that of reading a run.
    allowed: useCanCall(useWorkflowsClient(), "workflows.runs.get").allowed,
    concerns,
    read: () => queryClient.invalidateQueries({queryKey}),
  })
}
