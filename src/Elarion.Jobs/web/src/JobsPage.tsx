// The jobs: the filter of `jobs.list`, the matching jobs newest first a page at a time (keyset paging), and the change
// of every job of the filter (FR-032). Styling is design tokens and Elarion's components only.
import {useState, type FormEvent} from "react"
import {RefreshCw} from "lucide-react"
import {Button, DataTable, Field, Input, PageHeader, defineColumns, cn} from "@swimmesberger/elarion-ui"
import {useCanCall, useLabels, useList, ShellLink} from "@swimmesberger/elarion-ui-headless/react"
import {ManyAtOnce} from "./ManyAtOnce.js"
import {useJobsClient} from "./generated/module-client.js"
import type {JobFilter, JobRow} from "./types.js"
import {emptyFilterForm, jobStates, toForm, toJobFilter, type JobFilterForm, type JobsAddress} from "./filter.js"
import {useFollowJobList} from "./follow.js"
import {isPostponed, progressText, shorten} from "./format.js"
import {Modules} from "./generated/vocabulary.js"
import {JobTime} from "./JobTime.js"
import {Sections} from "./sections.js"
import {StateBadge} from "./StateBadge.js"

export function JobsPage({address = {}}: { readonly address?: JobsAddress }) {
  const client = useJobsClient()
  const labels = useLabels()
  const [opened] = useState(() => toForm(address, labels.timeZone))
  const [initial] = useState(() => ({filters: {filter: toJobFilter(opened, labels.timeZone)}}))
  const list = useList(client, "jobs.list", {paging: "keyset", initial})
  const mayGet = useCanCall(client, "jobs.get").allowed
  useFollowJobList()
  const filter = list.params.filter as JobFilter | undefined

  const columns = defineColumns<JobRow>((c) => [
    c.custom("id", {
      label: "jobs.column.id",
      className: "font-mono text-xs",
      cell: (job) => mayGet
        ? <ShellLink module={Modules.Jobs} to="~/$jobId" params={{jobId: job.id}} title={job.id} className="underline-offset-4 hover:underline">{job.id.slice(0, 8)}</ShellLink>
        : <span title={job.id}>{job.id.slice(0, 8)}</span>,
    }),
    c.text("name", {label: "jobs.column.name"}),
    c.custom("key", {label: "jobs.column.key", className: "text-muted-foreground", cell: (job) => job.key ?? labels.t("jobs.none")}),
    c.text("queue", {label: "jobs.column.queue"}),
    c.custom("state", {
      label: "jobs.column.state",
      className: "max-w-xs",
      cell: (job) => {
        const reason = isPostponed(job) ? job.postponement?.reason : undefined
        return (
          <span className="flex flex-col items-start gap-1">
            <StateBadge job={job}/>
            {reason !== null && reason !== undefined && <span className="text-xs text-muted-foreground" title={reason}>{shorten(reason)}</span>}
          </span>
        )
      },
    }),
    c.number("attempts", {label: "jobs.column.attempts", align: "right", className: "tabular-nums"}),
    c.relativeTime("enqueuedAt", {label: "jobs.column.enqueuedAt"}),
    c.custom("endedAt", {label: "jobs.column.endedAt", cell: (job) => <JobTime value={job.endedAt}/>}),
    c.custom("lastError", {
      label: "jobs.column.lastError",
      className: "max-w-xs text-muted-foreground",
      cell: (job) => job.lastError === null || job.lastError === undefined
        ? labels.t("jobs.none")
        : <span title={job.lastError.message}>{shorten(job.lastError.message)}</span>,
    }),
    c.custom("progress", {
      label: "jobs.column.progress",
      cell: (job) => progressText(labels, job.progress) ?? labels.t("jobs.none"),
    }),
  ])

  return (
    <section>
      <PageHeader
        title={labels.t("jobs.page.title")}
        description={labels.t("jobs.page.description")}
        actions={
          <Button variant="outline" size="sm" onClick={list.refetch} disabled={list.isFetching}>
            <RefreshCw aria-hidden className={cn(list.isFetching && "animate-spin")}/>
            {labels.t("jobs.refresh")}
          </Button>
        }
      />
      <Sections current="jobs"/>
      <FilterForm opened={opened} onApply={(next) => list.setFilter("filter", next)}/>
      <ManyAtOnce key={JSON.stringify(filter)} filter={filter}/>
      <DataTable list={list} columns={columns} label={labels.t("jobs.table.label")} empty={labels.t("jobs.table.empty")}/>
    </section>
  )
}

/** The filter's form; Apply hands the request's filter (undefined for none) to the list. */
export function FilterForm({opened, onApply}: {
  readonly opened: JobFilterForm
  readonly onApply: (filter: JobFilter | undefined) => void
}) {
  const labels = useLabels()
  const [form, setForm] = useState(opened)
  const set = (part: keyof JobFilterForm) => (event: { target: { value: string } }) =>
    setForm((current) => ({...current, [part]: event.target.value}))
  const submit = (event: FormEvent) => {
    event.preventDefault()
    onApply(toJobFilter(form, labels.timeZone))
  }
  const text = (part: "name" | "queue" | "key" | "trace") => (
    <Field label={`jobs.filter.${part}`}>
      {(control) => <Input {...control} value={form[part]} onChange={set(part)}/>}
    </Field>
  )
  const time = (part: "enqueuedFrom" | "enqueuedBefore" | "endedFrom" | "endedBefore") => (
    <Field label={`jobs.filter.${part}`}>
      {(control) => <Input {...control} type="datetime-local" value={form[part]} onChange={set(part)}/>}
    </Field>
  )
  return (
    <form role="search" aria-label={labels.t("jobs.filter.label")} onSubmit={submit} className="mb-4 flex flex-col gap-3 rounded-lg border p-3">
      <div className="grid gap-3 sm:grid-cols-2 lg:grid-cols-4">
        {text("name")}
        {text("queue")}
        <Field label="jobs.filter.state">
          {(control) => (
            <select
              {...control}
              value={form.state}
              onChange={set("state")}
              className="h-9 w-full rounded-md border border-input bg-transparent px-3 text-sm shadow-xs outline-none focus-visible:border-ring focus-visible:ring-[3px] focus-visible:ring-ring/50"
            >
              <option value="">{labels.t("jobs.filter.state.any")}</option>
              {jobStates.map((state) => <option key={state} value={state}>{labels.t(`jobs.state.${state}`)}</option>)}
            </select>
          )}
        </Field>
        {text("key")}
        {time("enqueuedFrom")}
        {time("enqueuedBefore")}
        {time("endedFrom")}
        {time("endedBefore")}
        {text("trace")}
      </div>
      <div className="flex gap-2">
        <Button type="submit" size="sm">{labels.t("jobs.filter.apply")}</Button>
        <Button
          type="button"
          size="sm"
          variant="ghost"
          onClick={() => {
            setForm(emptyFilterForm)
            onApply(undefined)
          }}
        >
          {labels.t("jobs.filter.clear")}
        </Button>
      </div>
    </form>
  )
}
