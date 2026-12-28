// What the application's search finds of this module: a job by its exact id, the jobs of an exact key, and those a
// trace enqueued, by the trace id an error message shows. The server is asked only for a text that can be one.
import {isId, isTraceId, unlessMissing} from "@swimmesberger/elarion-ui-headless"
import type {SearchContext, SearchResult} from "@swimmesberger/elarion-ui-headless/react"
import {withTime} from "./filter.js"
import {createJobsClient} from "./generated/module-client.js"
import {Modules, Permissions} from "./generated/vocabulary.js"
import type {JobRow} from "./types.js"

/** A key as a job stores it: `scope:value`. */
const KEY = /^[^\s:]+:\S+$/
const MOST = 5

export async function searchJobs(text: string, {signal, transport, can}: SearchContext): Promise<readonly SearchResult[]> {
  if (isId(text)) {
    const found = await unlessMissing(createJobsClient(transport).call("jobs.get", {id: text}, {signal}))
    return found === undefined ? [] : [hit(found.job)]
  }
  const filter = isTraceId(text) ? withTime(text, {}) : KEY.test(text) ? {key: text} : undefined
  if (filter === undefined || !can(Permissions.jobs.list)) return []
  return (await createJobsClient(transport).call("jobs.list", {filter, size: MOST}, {signal})).items.map(hit)
}

function hit(job: JobRow): SearchResult {
  return {id: job.id, title: job.name, description: job.key ?? job.id, to: "~/$jobId", module: Modules.Jobs, params: {jobId: job.id}}
}
