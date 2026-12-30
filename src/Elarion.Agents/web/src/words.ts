// What the pages say about an agent and a task, and what they conclude from what the operations answer.
import type {Labels} from "@swimmesberger/elarion-ui-headless"
import type {Agent, HeardOccasion, Occasion, Task} from "./types.js"

export function has<T>(value: T | null | undefined): value is T {
  return value !== null && value !== undefined
}

/** An agent hears what its account may know of and nobody muted. */
export function hears({holdsPermission, isMuted}: HeardOccasion): boolean {
  return holdsPermission && !isMuted
}

export type AgentState = "Running" | "Hindered" | "NotSetUp" | "Off"

/** Whether an agent wakes, and what is missing when it does not. */
export function stateOf({isOn, hindrance}: Pick<Agent, "isOn" | "hindrance">): AgentState {
  if (hindrance === "NoInstructions") return "NotSetUp"
  if (!isOn) return "Off"
  return has(hindrance) ? "Hindered" : "Running"
}

export function hasEnded({state}: Pick<Task, "state">): boolean {
  return state !== "Waiting" && state !== "Running"
}

/** What woke the agent: the titles of the occasions where the person may see them, and their names otherwise. */
export function wakerText(labels: Labels, {wokenBy, occasions}: Pick<Task, "wokenBy" | "occasions">, titles: ReadonlyMap<string, string>): string {
  const names = occasions.map((name) => titles.get(name) ?? name).join(", ")
  if (wokenBy === "Occasion") return names
  const waker = labels.t(`independentAgents.wokenBy.${wokenBy}`)
  // A repeated task has the occasions of the first.
  return names === "" ? waker : labels.t("independentAgents.wokenBy.repeated", {waker, occasions: names})
}

export function titlesOf(occasions: readonly Pick<Occasion, "name" | "title">[] | undefined): ReadonlyMap<string, string> {
  return new Map(occasions?.map(({name, title}) => [name, title]))
}
