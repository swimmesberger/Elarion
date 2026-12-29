// Small parts the pages share: the state of a run and of a record, a time, and an error in the module's words.
import {Badge, ErrorState, RelativeTime, type ErrorStateProps} from "@swimmesberger/elarion-ui"
import {useLabels} from "@swimmesberger/elarion-ui-headless/react"
import type {StateChoice} from "./address.js"
import type {Run, RunStep} from "./types.js"
import {errorText, has} from "./words.js"

type Tone = "default" | "secondary" | "success" | "warning" | "destructive" | "outline"

const RUNS: Readonly<Record<StateChoice, Tone>> = {
  Running: "default", InTrouble: "warning", Stalled: "warning", Succeeded: "success", Failed: "destructive", Cancelled: "outline",
}
const STEPS: Readonly<Record<RunStep["state"], Tone>> = {Succeeded: "success", Failed: "destructive", Waiting: "secondary", TimedOut: "warning"}

/** Where a run stands. A run in trouble is running too, and says that it is in trouble. */
export function RunBadge({run: {state, trouble}}: { readonly run: Pick<Run, "state" | "trouble"> }) {
  const labels = useLabels()
  const shown = has(trouble) ? "InTrouble" : state
  return <Badge variant={RUNS[shown]} data-state={shown}>{labels.t(`workflows.state.${shown}`)}</Badge>
}

/** What became of a record of a run. */
export function StepBadge({state}: { readonly state: RunStep["state"] }) {
  const labels = useLabels()
  return <Badge variant={STEPS[state]} data-state={state}>{labels.t(`workflows.stepState.${state}`)}</Badge>
}

/** A time, or the page's sign for none. */
export function Time({value}: { readonly value: string | null | undefined }) {
  const labels = useLabels()
  return has(value) ? <RelativeTime value={value}/> : <>{labels.t("workflows.none")}</>
}

/** Elarion's error state with the module's text for the module's codes. */
export function WorkflowsError(props: Omit<ErrorStateProps, "message">) {
  return <ErrorState message={errorText(props.error)} {...props}/>
}
