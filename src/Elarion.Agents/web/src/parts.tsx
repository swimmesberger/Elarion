// Small parts the pages share.
import type {ReactNode} from "react"
import {Badge, RelativeTime} from "@swimmesberger/elarion-ui"
import {ShellLink, useLabels} from "@swimmesberger/elarion-ui-headless/react"
import {Modules} from "./generated/vocabulary.js"
import type {Agent, Task} from "./types.js"
import {has, hasEnded, stateOf, type AgentState} from "./words.js"

type Tone = "default" | "secondary" | "success" | "warning" | "destructive" | "outline"

const AGENTS: Readonly<Record<AgentState, Tone>> = {Running: "success", Hindered: "warning", NotSetUp: "outline", Off: "secondary"}
const TASKS: Readonly<Record<Task["state"], Tone>> = {
  Waiting: "secondary", Running: "default", Completed: "success", Failed: "destructive", Interrupted: "warning", Expired: "warning", Cancelled: "outline",
}

export const LINK = "underline-offset-4 hover:underline"

export function AgentBadge({agent}: { readonly agent: Pick<Agent, "isOn" | "hindrance"> }) {
  const labels = useLabels()
  const state = stateOf(agent)
  return <Badge variant={AGENTS[state]} data-state={state}>{labels.t(`independentAgents.state.${state}`)}</Badge>
}

export function TaskBadge({state}: Pick<Task, "state">) {
  const labels = useLabels()
  return <Badge variant={TASKS[state]} data-state={state}>{labels.t(`independentAgents.taskState.${state}`)}</Badge>
}

/** Whether a task changed something. It follows from the commands that succeeded, and not from what the agent says. */
export function Effect({task}: { readonly task: Pick<Task, "changedSomething" | "state"> }) {
  const labels = useLabels()
  if (task.changedSomething) return <Badge variant="outline">{labels.t("independentAgents.effect.Changed")}</Badge>
  return <span className="text-muted-foreground">{labels.t(hasEnded(task) ? "independentAgents.effect.ChangedNothing" : "independentAgents.none")}</span>
}

export function Time({value}: { readonly value: string | null | undefined }) {
  const labels = useLabels()
  return has(value) ? <RelativeTime value={value}/> : <>{labels.t("independentAgents.none")}</>
}

/** A text of a person, of the application or of a model, as it is: never read as markup. */
export function PlainText({children}: { readonly children: string }) {
  return <p className="max-w-3xl rounded-lg border px-4 py-3 text-sm whitespace-pre-wrap wrap-anywhere">{children}</p>
}

export function Section({title, description, children}: { readonly title: string; readonly description?: string; readonly children: ReactNode }) {
  const labels = useLabels()
  return (
    <section aria-label={labels.t(title)} className="flex flex-col gap-2">
      <h2 className="text-sm font-medium">{labels.t(title)}</h2>
      {description !== undefined && <p className="max-w-3xl text-sm text-muted-foreground">{labels.t(description)}</p>}
      {children}
    </section>
  )
}

export function BackToAgents() {
  const labels = useLabels()
  return <ShellLink module={Modules.IndependentAgents} to="~/" className="hover:text-foreground">{labels.t("independentAgents.title")}</ShellLink>
}
