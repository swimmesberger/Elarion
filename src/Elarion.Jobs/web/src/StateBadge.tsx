// A job's state as a badge: a failure stands out, a run in progress is marked, an end is quiet.
import {Badge} from "@swimmesberger/elarion-ui"
import {useLabels} from "@swimmesberger/elarion-ui-headless/react"
import type {JobState} from "./client.js"

const VARIANTS: Readonly<Record<JobState, "default" | "secondary" | "destructive" | "outline">> = {
  Waiting: "secondary",
  Running: "default",
  Succeeded: "outline",
  Failed: "destructive",
  Interrupted: "destructive",
  Cancelled: "outline",
  Superseded: "outline",
}

export function StateBadge({state}: { readonly state: JobState }) {
  const labels = useLabels()
  return <Badge variant={VARIANTS[state]} data-state={state}>{labels.t(`jobs.state.${state}`)}</Badge>
}
