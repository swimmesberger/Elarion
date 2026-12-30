// What the pages say for a refused call.
import {classifyError} from "@swimmesberger/elarion-ui-headless"

const CODES: Readonly<Record<string, string>> = {
  "independent_agents.not_found": "independentAgents.error.notFound",
  "independent_agents.changed": "independentAgents.error.changed",
  "independent_agents.task_not_found": "independentAgents.error.taskNotFound",
  "independent_agents.task_not_ended": "independentAgents.error.taskNotEnded",
  "independent_agents.store_required": "independentAgents.error.storeRequired",
  "independent_agents.off": "independentAgents.error.off",
  "independent_agents.caused_by_itself": "independentAgents.error.causedByItself",
  "independent_agents.no_instructions": "independentAgents.error.noInstructions",
}

export function messageOf(error: unknown): string | undefined {
  return CODES[classifyError(error).code]
}

export function wasChanged(error: unknown): boolean {
  return classifyError(error).code === "independent_agents.changed"
}
