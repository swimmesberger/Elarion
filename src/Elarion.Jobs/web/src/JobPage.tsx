// One job (`jobs.get`): what the list shows of it, its progress with its time, its last error in full, the stored
// command and the saved state as formatted JSON, and retry and cancel with their outcomes. The job is a query under
// `["jobs.get", {id}]`, the key the generated invalidations of retry and cancel name and the key a later subscription
// to the job's client events touches (follow.ts).
import {useState} from "react"
import {useQuery} from "@tanstack/react-query"
import {RefreshCw} from "lucide-react"
import {Button, CopyButton, Fact, Facts, PageHeader, Progress, QueryState, RelatedLinks, cn} from "@swimmesberger/elarion-ui"
import {formatTimeSpan, type ErrorView} from "@swimmesberger/elarion-ui-headless"
import {RecordLink, ShellLink, useCommand, useLabels, useShell} from "@swimmesberger/elarion-ui-headless/react"
import {useJobsClient} from "./generated/module-client.js"
import type {JobRow, JobsMethods} from "./types.js"
import {useFollowJob} from "./follow.js"
import {formatJson, progressText} from "./format.js"
import {Modules} from "./generated/vocabulary.js"
import {JobsError, jobsErrorText} from "./JobsError.js"
import {JobTime} from "./JobTime.js"
import {StateBadge} from "./StateBadge.js"

type Details = JobsMethods["jobs.get"]["result"]

export function JobPage({jobId}: { readonly jobId: string }) {
  const client = useJobsClient()
  const labels = useLabels()
  const params = {id: jobId}
  const query = useQuery({
    queryKey: ["jobs.get", params],
    queryFn: ({signal}) => client.call("jobs.get", params, {signal}),
  })
  useFollowJob(jobId)
  const job = query.data?.job
  return (
    <section>
      <PageHeader
        back={<ShellLink module={Modules.Jobs} to="~/" className="hover:text-foreground">{labels.t("jobs.detail.back")}</ShellLink>}
        title={labels.t("jobs.detail.title", {name: job?.name ?? ""})}
        description={<span className="font-mono text-xs">{jobId}</span>}
        actions={
          <Button variant="outline" size="sm" onClick={() => void query.refetch()} disabled={query.isFetching}>
            <RefreshCw aria-hidden className={cn(query.isFetching && "animate-spin")}/>
            {labels.t("jobs.refresh")}
          </Button>
        }
      />
      <QueryState query={query} message={jobsErrorText}>{(details) => <JobDetails details={details}/>}</QueryState>
    </section>
  )
}

function JobDetails({details}: { readonly details: Details }) {
  const labels = useLabels()
  const {job} = details
  return (
    <div className="flex flex-col gap-6">
      <JobActions job={job}/>
      <RelatedLinks resource="jobs" id={job.id} traceId={job.traceId} at={job.enqueuedAt}/>
      <Facts>
        <Fact label="jobs.detail.name">{job.name}</Fact>
        <Fact label="jobs.detail.key">{job.key ?? labels.t("jobs.none")}</Fact>
        <Fact label="jobs.detail.queue">{job.queue}</Fact>
        {job.parent !== null && job.parent !== undefined && <Fact label="jobs.detail.parent"><Parent parent={job.parent}/></Fact>}
        {job.role !== null && job.role !== undefined && <Fact label="jobs.detail.role">{job.role}</Fact>}
        <Fact label="jobs.detail.state">
          <div className="flex flex-col items-start gap-1">
            <StateBadge job={job}/>
            {(job.blocked || job.holdsKey) && (
              <span className="text-muted-foreground">{labels.t(job.blocked ? "jobs.detail.blocked" : "jobs.detail.holdsKey")}</span>
            )}
          </div>
        </Fact>
        <Fact label="jobs.detail.attempts">{labels.formatNumber(job.attempts)}</Fact>
        <Fact label="jobs.detail.enqueuedAt"><JobTime value={job.enqueuedAt}/></Fact>
        <Fact label="jobs.detail.dueAt"><JobTime value={job.dueAt}/></Fact>
        <Fact label="jobs.detail.startedAt"><JobTime value={job.startedAt}/></Fact>
        <Fact label="jobs.detail.endedAt"><JobTime value={job.endedAt}/></Fact>
        {job.plannedFor !== null && job.plannedFor !== undefined && <Fact label="jobs.detail.plannedFor"><JobTime value={job.plannedFor}/></Fact>}
        {job.traceId !== null && job.traceId !== undefined && (
          <Fact label="jobs.detail.trace" action={<CopyButton text={job.traceId} what="jobs.detail.trace.what"/>}>
            <span className="font-mono text-xs wrap-anywhere">{job.traceId}</span>
          </Fact>
        )}
        <Fact label="jobs.detail.progress"><JobProgress progress={job.progress}/></Fact>
        <Fact label="jobs.detail.postponement"><Postponement postponement={job.postponement}/></Fact>
        <Fact label="jobs.detail.lastError">
          {job.lastError === null || job.lastError === undefined ? labels.t("jobs.detail.lastError.none") : (
            <div className="flex flex-col gap-1">
              <span className="font-mono text-xs text-muted-foreground">{job.lastError.kind} · {job.lastError.code}</span>
              <span className="whitespace-pre-wrap">{job.lastError.message}</span>
            </div>
          )}
        </Fact>
      </Facts>
      <Json title={labels.t("jobs.detail.command")} value={details.command}/>
      {details.savedState === null || details.savedState === undefined
        ? <p className="text-sm text-muted-foreground">{labels.t("jobs.detail.savedState.none")}</p>
        : <Json title={labels.t("jobs.detail.savedState")} value={details.savedState}/>}
    </div>
  )
}

// What the job was enqueued for, a workflow run today, as a link where a module's page shows it.
function Parent({parent}: { readonly parent: NonNullable<JobRow["parent"]> }) {
  return (
    <span className="font-mono text-xs wrap-anywhere">
      <RecordLink resource={parent.resource} id={parent.id} className="underline-offset-4 hover:underline"/>
    </span>
  )
}

function JobProgress({progress}: { readonly progress: JobRow["progress"] }) {
  const labels = useLabels()
  const text = progressText(labels, progress)
  if (progress === null || progress === undefined || text === undefined) return <>{labels.t("jobs.detail.progress.none")}</>
  return (
    <div className="flex max-w-md flex-col gap-1">
      {progress.percent !== null && progress.percent !== undefined && <Progress value={progress.percent} aria-label={labels.t("jobs.detail.progress")}/>}
      <span>{text}</span>
      <span className="text-xs text-muted-foreground">
        {labels.t("jobs.detail.progress.reportedAt", {time: labels.formatDateTime(progress.reportedAt)})}
      </span>
    </div>
  )
}

// How long the job was postponed beside its limit, which a node that does not know the job cannot tell, and why.
function Postponement({postponement}: { readonly postponement: JobRow["postponement"] }) {
  const labels = useLabels()
  if (postponement === null || postponement === undefined) return <>{labels.t("jobs.detail.postponement.none")}</>
  const {count, limit, reason} = postponement
  const total = formatTimeSpan(postponement.total, labels)
  return (
    <div className="flex flex-col gap-1">
      <span>
        {limit === null || limit === undefined
          ? labels.t("jobs.detail.postponement.total", {total, count})
          : labels.t("jobs.detail.postponement.limited", {total, limit: formatTimeSpan(limit, labels), count})}
      </span>
      {reason !== null && reason !== undefined && <span className="whitespace-pre-wrap text-muted-foreground">{reason}</span>}
    </div>
  )
}

function Json({title, value}: { readonly title: string; readonly value: unknown }) {
  return (
    <section aria-label={title} className="flex flex-col gap-2">
      <h2 className="text-sm font-medium">{title}</h2>
      <pre className="max-h-96 overflow-auto rounded-md border bg-muted/40 p-3 font-mono text-xs">{formatJson(value)}</pre>
    </section>
  )
}

// Retry and cancel, each offered only to a caller who may call it (FR-031), each with its outcome in words.
function JobActions({job}: { readonly job: JobRow }) {
  const client = useJobsClient()
  const labels = useLabels()
  const shell = useShell()
  const [outcome, setOutcome] = useState<string | undefined>(undefined)
  const [error, setError] = useState<ErrorView | undefined>(undefined)
  const retry = useCommand(client, "jobs.retry", {
    notifyErrors: false,
    onSuccess: (result) => setOutcome(labels.t(`jobs.retry.outcome.${result.outcome}`)),
    onError: setError,
  })
  const cancel = useCommand(client, "jobs.cancel", {
    notifyErrors: false,
    onSuccess: (result) => setOutcome(labels.t(`jobs.cancel.outcome.${result.outcome}`)),
    onError: setError,
  })
  if (!retry.allowed.allowed && !cancel.allowed.allowed) return null
  const start = () => {
    setOutcome(undefined)
    setError(undefined)
  }
  return (
    <div className="flex flex-col gap-2">
      <div className="flex gap-2">
        {retry.allowed.allowed && (
          <Button size="sm" disabled={retry.isPending} onClick={() => {
            start()
            void retry.submit({id: job.id})
          }}>
            {labels.t("jobs.retry.action")}
          </Button>
        )}
        {cancel.allowed.allowed && (
          <Button size="sm" variant="outline" disabled={cancel.isPending} onClick={async () => {
            start()
            const confirmed = await shell.confirm({
              title: labels.t("jobs.cancel.confirm.title"),
              description: labels.t("jobs.cancel.confirm.description"),
              confirmLabel: labels.t("jobs.cancel.action"),
              destructive: true,
            })
            if (confirmed) void cancel.submit({id: job.id})
          }}>
            {labels.t("jobs.cancel.action")}
          </Button>
        )}
      </div>
      {outcome !== undefined && <p role="status" className="text-sm">{outcome}</p>}
      <JobsError compact error={error}/>
    </div>
  )
}
