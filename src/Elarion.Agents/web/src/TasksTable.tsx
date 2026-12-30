// Tasks, newest first a page at a time: what woke the agent, where the task stands and what came of it (spec 0167, FR-051 to FR-053).
import {DataTable, defineColumns, EmptyState} from "@swimmesberger/elarion-ui"
import {ShellLink, useCanCall, useLabels, useList} from "@swimmesberger/elarion-ui-headless/react"
import {useIndependentAgentsClient} from "./generated/module-client.js"
import {Modules} from "./generated/vocabulary.js"
import {Effect, LINK, TaskBadge, Time} from "./parts.js"
import {useOccasions} from "./queries.js"
import type {Task, TaskFilter} from "./types.js"
import {has, titlesOf, wakerText} from "./words.js"

export function TasksTable({filter, of, empty}: {
  readonly filter: TaskFilter
  /** The tasks of one agent do not name it. */
  readonly of?: "agent"
  /** The label of what an empty list means. */
  readonly empty: string
}) {
  const client = useIndependentAgentsClient()
  const labels = useLabels()
  const list = useList(client, "independentAgents.tasks.list", {paging: "keyset", params: filter})
  const titles = titlesOf(useOccasions().data?.occasions)
  const mayGet = useCanCall(client, "independentAgents.tasks.get").allowed
  const columns = defineColumns<Task>((c) => [
    c.custom("givenAt", {
      label: "independentAgents.tasks.givenAt",
      cell: ({id, givenAt}) => mayGet
        ? <ShellLink module={Modules.IndependentAgents} to="~/tasks/$taskId" params={{taskId: id}} className={`font-medium ${LINK}`}><Time value={givenAt}/></ShellLink>
        : <Time value={givenAt}/>,
    }),
    ...(of === "agent" ? [] : [c.custom("agentName", {
      label: "independentAgents.agent", className: "max-w-xs whitespace-normal wrap-anywhere",
      cell: ({agentName}: Task) => agentName ?? labels.t("independentAgents.gone"),
    })]),
    c.custom("wokenBy", {
      label: "independentAgents.wokenBy", className: "max-w-sm whitespace-normal wrap-anywhere",
      cell: (task) => (
        <span className="flex flex-col">
          <span>{wakerText(labels, task, titles)}</span>
          {has(task.key) && <span className="text-xs text-muted-foreground">{task.key}</span>}
        </span>
      ),
    }),
    c.custom("state", {
      label: "independentAgents.column.state",
      cell: (task) => (
        <span className="flex flex-col items-start gap-0.5">
          <TaskBadge state={task.state}/>
          {has(task.waitsFor) && <span className="text-xs text-muted-foreground">{labels.t(`independentAgents.waitsFor.${task.waitsFor}`)}</span>}
        </span>
      ),
    }),
    c.custom("changedSomething", {label: "independentAgents.effect", cell: (task) => <Effect task={task}/>}),
    c.custom("tokens", {label: "independentAgents.tokens", cell: ({tokens}) => labels.formatNumber(tokens)}),
  ])
  return (
    <DataTable
      list={list} columns={columns} label={labels.t("independentAgents.tasks")}
      empty={<EmptyState className="border-0" title={labels.t(empty)}/>}
    />
  )
}
