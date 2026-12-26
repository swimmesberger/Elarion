// A job's state as a badge in the tone of its state: a failure stands out, a run in progress is marked, and an end nobody
// has to look at is quiet. A job that waits because a busy service postponed it says so instead of "waiting" (spec 0092,
// FR-027), and so does one that waits behind another job of its ordered key (spec 0104, FR-025).
import {Badge} from "@swimmesberger/elarion-ui"
import {useLabels} from "@swimmesberger/elarion-ui-headless/react"
import type {JobRow, JobState} from "./types.js"
import {isPostponed} from "./format.js"

const VARIANTS: Readonly<Record<JobState, "default" | "secondary" | "success" | "destructive" | "outline">> = {
  Waiting: "secondary",
  Running: "default",
  Succeeded: "success",
  Failed: "destructive",
  Interrupted: "destructive",
  Cancelled: "outline",
  Superseded: "outline",
}

export function StateBadge({job}: { readonly job: JobRow }) {
  const labels = useLabels()
  const {state} = job
  const postponed = isPostponed(job)
  return (
    <Badge variant={postponed ? "warning" : VARIANTS[state]} data-state={state}>
      {labels.t(job.blocked ? "jobs.state.blocked" : postponed ? "jobs.state.postponed" : `jobs.state.${state}`)}
    </Badge>
  )
}
