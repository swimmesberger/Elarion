// What the application's search finds of this module: a run by its exact id, the runs of an exact key, which is how a person knows
// a run (an order's number), and those a trace started, by the trace id an error message shows.
import {isId, isTraceId, unlessMissing} from "@swimmesberger/elarion-ui-headless"
import type {SearchContext, SearchResult} from "@swimmesberger/elarion-ui-headless/react"
import {toFilter} from "./address.js"
import {createWorkflowsClient} from "./generated/module-client.js"
import {Modules, Permissions} from "./generated/vocabulary.js"
import type {Run} from "./types.js"
import {workflowTitle} from "./words.js"

const MOST = 5

export async function searchRuns(text: string, {signal, transport, labels, can}: SearchContext): Promise<readonly SearchResult[]> {
  const client = createWorkflowsClient(transport)
  const mayList = can(Permissions["workflows.runs"].list)
  const runsOf = async (address: Parameters<typeof toFilter>[0]) =>
    (await client.call("workflows.runs.list", {filter: toFilter(address), size: MOST}, {signal})).items
  // A key can be an id or look like a trace too, so each is asked for what it can be.
  const found = await Promise.all([
    isId(text) ? unlessMissing(client.call("workflows.runs.get", {id: text}, {signal})).then((details) => details === undefined ? [] : [details.run]) : [],
    mayList ? runsOf({key: text}) : [],
    mayList && isTraceId(text) ? runsOf({trace: text}) : [],
  ])
  const runs = new Map(found.flat().map((run): [string, Run] => [run.id, run]))
  return [...runs.values()].slice(0, MOST).map(({id, key, workflow, state}) => ({
    id, title: key, description: `${workflowTitle(labels, workflow)} · ${labels.t(`workflows.state.${state}`)}`,
    to: "~/runs/$runId", module: Modules.Workflows, params: {runId: id},
  }))
}
