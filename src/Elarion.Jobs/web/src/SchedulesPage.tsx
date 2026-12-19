// The schedules (`jobs.schedules.list`): each with its definition, next time, last job and pause; pause with a note,
// resume and run now, each offered only to a caller who may call it (FR-031). A refusal `jobs.application_wide` is
// said as what it is.
import {useState} from "react"
import {Button, DataTable, PageHeader, defineColumns} from "@swimmesberger/elarion-ui"
import {ShellLink, useCanCall, useCommand, useLabels, useList} from "@swimmesberger/elarion-ui-headless/react"
import {useJobsClient, type ScheduleRow} from "./client.js"
import {errorText} from "./errors.js"
import {Modules} from "./generated/vocabulary.js"
import {PauseDialog} from "./PauseDialog.js"
import {Forbidden, Refresh} from "./QueuesPage.js"
import {Sections} from "./sections.js"

export function SchedulesPage() {
  const client = useJobsClient()
  const mayList = useCanCall(client, "jobs.schedules.list").allowed
  return mayList ? <Schedules/> : <Forbidden/>
}

function Schedules() {
  const client = useJobsClient()
  const labels = useLabels()
  const list = useList(client, "jobs.schedules.list", {paging: "none", rows: (result) => result.schedules, rowKey: (schedule) => schedule.name})
  const mayGet = useCanCall(client, "jobs.get").allowed
  const mayPause = useCanCall(client, "jobs.schedules.pause").allowed
  const mayResume = useCanCall(client, "jobs.schedules.resume").allowed
  const mayRun = useCanCall(client, "jobs.schedules.runNow").allowed
  const [pausing, setPausing] = useState<string | undefined>(undefined)
  const [error, setError] = useState<string | undefined>(undefined)
  const onError = (failure: unknown) => setError(errorText(labels, failure))
  const pause = useCommand(client, "jobs.schedules.pause", {
    notifyErrors: false,
    successMessage: (schedule) => labels.t("jobs.schedules.paused", {name: schedule.name}),
    onSuccess: () => setPausing(undefined),
    onError: (failure) => {
      setPausing(undefined)
      onError(failure)
    },
  })
  const resume = useCommand(client, "jobs.schedules.resume", {
    notifyErrors: false,
    successMessage: (schedule) => labels.t("jobs.schedules.resumed", {name: schedule.name}),
    onError,
  })
  // A run is a new job: the job list is stale too.
  const runNow = useCommand(client, "jobs.schedules.runNow", {
    notifyErrors: false,
    invalidate: {also: [["jobs.list"]]},
    successMessage: (_, params) => labels.t("jobs.schedules.ran", {name: params.name}),
    onError,
  })
  const act = (run: () => void) => () => {
    setError(undefined)
    run()
  }
  const columns = defineColumns<ScheduleRow>((c) => [
    c.text("name", {label: "jobs.schedules.column.name"}),
    c.custom("definition", {
      label: "jobs.schedules.column.definition",
      className: "font-mono text-xs",
      cell: (schedule) => {
        const when = schedule.cron !== null && schedule.cron !== undefined
          ? [schedule.cron, schedule.timeZone].filter(Boolean).join(" ")
          : schedule.every !== null && schedule.every !== undefined ? labels.t("jobs.schedules.every", {every: schedule.every}) : labels.t("jobs.none")
        return schedule.isEnabled ? when : `${when} · ${labels.t("jobs.schedules.disabled")}`
      },
    }),
    c.custom("nextAt", {
      label: "jobs.schedules.column.nextAt",
      cell: (schedule) => schedule.nextAt === null || schedule.nextAt === undefined ? labels.t("jobs.none") : labels.formatDateTime(schedule.nextAt),
    }),
    c.custom("lastJob", {
      label: "jobs.schedules.column.lastJob",
      className: "font-mono text-xs",
      cell: (schedule) => {
        const id = schedule.lastJobId
        if (id === null || id === undefined) return labels.t("jobs.none")
        return mayGet
          ? <ShellLink module={Modules.Jobs} to="~/$jobId" params={{jobId: id}} title={id} className="underline-offset-4 hover:underline">{id.slice(0, 8)}</ShellLink>
          : <span title={id}>{id.slice(0, 8)}</span>
      },
    }),
    c.custom("pause", {
      label: "jobs.schedules.column.pause",
      cell: (schedule) => !schedule.isPaused ? labels.t("jobs.none") : (
        <span className="flex flex-col">
          {schedule.pausedAt !== null && schedule.pausedAt !== undefined && <span>{labels.t("jobs.pausedSince", {time: labels.formatDateTime(schedule.pausedAt)})}</span>}
          {schedule.pauseNote !== null && schedule.pauseNote !== undefined && <span className="text-muted-foreground">{schedule.pauseNote}</span>}
        </span>
      ),
    }),
    ...(mayPause || mayResume || mayRun ? [c.custom("actions", {
      label: "elarion.action.actions",
      cell: (schedule) => (
        <span className="flex gap-2">
          {schedule.isPaused
            ? mayResume && (
              <Button size="sm" variant="outline" disabled={resume.isPending} onClick={act(() => void resume.submit({name: schedule.name}))}>
                {labels.t("jobs.schedules.resume")}
              </Button>
            )
            : mayPause && (
              <Button size="sm" variant="outline" onClick={act(() => setPausing(schedule.name))}>
                {labels.t("jobs.schedules.pause")}
              </Button>
            )}
          {mayRun && (
            <Button size="sm" variant="secondary" disabled={runNow.isPending} onClick={act(() => void runNow.submit({name: schedule.name}))}>
              {labels.t("jobs.schedules.runNow")}
            </Button>
          )}
        </span>
      ),
    })] : []),
  ])
  return (
    <section>
      <PageHeader
        title={labels.t("jobs.schedules.title")}
        description={labels.t("jobs.schedules.description")}
        actions={<Refresh fetching={list.isFetching} onClick={list.refetch}/>}
      />
      <Sections current="schedules"/>
      {error !== undefined && <p role="alert" className="mb-3 text-sm text-destructive">{error}</p>}
      <DataTable list={list} columns={columns} label={labels.t("jobs.schedules.table.label")} empty={labels.t("jobs.schedules.table.empty")}/>
      <PauseDialog
        title={labels.t("jobs.schedules.pause.title", {name: pausing ?? ""})}
        description={labels.t("jobs.schedules.pause.description")}
        open={pausing !== undefined}
        onOpenChange={(open) => !open && setPausing(undefined)}
        pending={pause.isPending}
        onPause={(note) => pausing !== undefined && void pause.submit({name: pausing, note})}
      />
    </section>
  )
}
