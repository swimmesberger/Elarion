// One task: what woke the agent, what it called and how that ended, and what it reports to those who may read it (spec 0167, FR-047,
// FR-051 to FR-053 and FR-055).
import {useState} from "react"
import {useQuery} from "@tanstack/react-query"
import {
  Badge, Button, ConfirmDialog, ErrorState, Fact, Facts, PageHeader, QueryState, RefreshButton, RelatedLinks, Table, TableBody, TableCell,
  TableHead, TableHeader, TableRow,
} from "@swimmesberger/elarion-ui"
import type {ErrorView} from "@swimmesberger/elarion-ui-headless"
import {RecordLink, ShellLink, useCanCall, useCommand, useLabels, useShell} from "@swimmesberger/elarion-ui-headless/react"
import {useIndependentAgentsClient} from "./generated/module-client.js"
import {Modules} from "./generated/vocabulary.js"
import {Effect, LINK, PlainText, Section, TaskBadge, Time} from "./parts.js"
import {ALSO, useOccasions} from "./queries.js"
import {messageOf} from "./refusals.js"
import type {Task, TaskCall, TaskView} from "./types.js"
import {has, hasEnded, titlesOf, wakerText} from "./words.js"

const FOLLOW_MS = 5_000

export function TaskPage({id}: { readonly id: string }) {
  const client = useIndependentAgentsClient()
  const labels = useLabels()
  const [error, setError] = useState<ErrorView | undefined>(undefined)
  const mayList = useCanCall(client, "independentAgents.tasks.list").allowed
  const query = useQuery({
    queryKey: ["independentAgents.tasks.get", {id}],
    queryFn: ({signal}) => client.call("independentAgents.tasks.get", {id}, {signal}),
    // The person who opens a task that runs wants to see what it does.
    refetchInterval: ({state}) => state.data !== undefined && !hasEnded(state.data.task) ? FOLLOW_MS : false,
  })
  const task = query.data?.task
  return (
    <section>
      <PageHeader
        back={mayList && <ShellLink module={Modules.IndependentAgents} to="~/tasks" className="hover:text-foreground">{labels.t("independentAgents.tasks")}</ShellLink>}
        title={task === undefined ? labels.t("independentAgents.task") : labels.t("independentAgents.task.of", {name: task.agentName ?? labels.t("independentAgents.gone")})}
        status={task !== undefined && <TaskBadge state={task.state}/>}
        actions={
          <>
            <RefreshButton fetching={query.isFetching} onClick={() => void query.refetch()}/>
            {task !== undefined && <Actions task={task} onError={setError}/>}
          </>
        }
      />
      {error !== undefined && <ErrorState compact error={error} message={messageOf(error)} className="mb-3"/>}
      <QueryState query={query} message={messageOf}>{(view) => <Details view={view}/>}</QueryState>
    </section>
  )
}

function Details({view}: { readonly view: TaskView }) {
  const labels = useLabels()
  const titles = titlesOf(useOccasions().data?.occasions)
  const {task, texts, textsLeftOut, ranBy, followsFrom, attempts, instructions, report, errorMessage, model, calls} = view
  const {id, serviceAccountId, agentName, key, givenAt, startedAt, endedAt, waitsFor, waitsUntil, errorCode} = task
  return (
    <div className="flex flex-col gap-6">
      <Facts>
        <Fact label="independentAgents.agent">
          <RecordLink resource="independentAgents" id={serviceAccountId} className={LINK}>{agentName ?? labels.t("independentAgents.gone")}</RecordLink>
        </Fact>
        <Fact label="independentAgents.wokenBy">{wakerText(labels, task, titles)}</Fact>
        {has(ranBy) && <Fact label="independentAgents.task.ranBy">{ranBy}</Fact>}
        {has(key) && <Fact label="independentAgents.task.key">{key}</Fact>}
        {has(followsFrom) && (
          <Fact label="independentAgents.task.followsFrom">
            <ShellLink module={Modules.IndependentAgents} to="~/tasks/$taskId" params={{taskId: followsFrom}} className={`font-mono text-xs ${LINK}`}>{followsFrom}</ShellLink>
          </Fact>
        )}
        <Fact label="independentAgents.effect"><Effect task={task}/></Fact>
        {(has(errorCode) || has(errorMessage)) && (
          <Fact label="independentAgents.task.error">
            {errorMessage}
            {has(errorCode) && <span className="block font-mono text-xs text-muted-foreground">{errorCode}</span>}
          </Fact>
        )}
        {has(waitsFor) && (
          <Fact label="independentAgents.task.waits">
            {labels.t(`independentAgents.waitsFor.${waitsFor}`)} {has(waitsUntil) && <>(<Time value={waitsUntil}/>)</>}
          </Fact>
        )}
        <Fact label="independentAgents.tasks.givenAt"><Time value={givenAt}/></Fact>
        {has(startedAt) && <Fact label="independentAgents.task.startedAt"><Time value={startedAt}/></Fact>}
        {has(endedAt) && <Fact label="independentAgents.task.endedAt"><Time value={endedAt}/></Fact>}
        {attempts > 1 && <Fact label="independentAgents.task.attempts">{labels.formatNumber(attempts)}</Fact>}
        {has(model) && <Fact label="independentAgents.task.model">{model}</Fact>}
        <Fact label="independentAgents.tokens">
          {labels.t("independentAgents.task.tokens", {input: labels.formatNumber(view.inputTokens), output: labels.formatNumber(view.outputTokens)})}
        </Fact>
      </Facts>
      {/* The id of a task is the id of its trace. */}
      <RelatedLinks resource="independentAgents.tasks" id={id} traceId={id.replaceAll("-", "")} at={givenAt}/>
      {task.hasReport && (
        <Section title="independentAgents.report" description="independentAgents.report.what">
          {has(report) ? <PlainText>{report}</PlainText> : <p className="text-sm">{labels.t("independentAgents.report.hidden")}</p>}
        </Section>
      )}
      <Section title="independentAgents.calls" description="independentAgents.calls.what">
        {calls.length === 0 ? <p className="text-sm">{labels.t("independentAgents.calls.none")}</p> : <Calls calls={calls} task={task}/>}
      </Section>
      {texts.length > 0 && (
        <Section title="independentAgents.texts">
          {textsLeftOut > 0 && <p className="text-sm text-muted-foreground">{labels.t("independentAgents.texts.leftOut", {count: labels.formatNumber(textsLeftOut)})}</p>}
          <ul className="flex flex-col gap-2">
            {texts.map(({occasion, text, at}, index) => (
              <li key={index} className="flex flex-col gap-1">
                <span className="text-xs text-muted-foreground">
                  {has(occasion) && <>{titles.get(occasion) ?? occasion}, </>}<Time value={at}/>
                </span>
                <PlainText>{text}</PlainText>
              </li>
            ))}
          </ul>
        </Section>
      )}
      {has(instructions) && <Section title="independentAgents.task.instructions"><PlainText>{instructions}</PlainText></Section>}
    </div>
  )
}

function Calls({calls, task}: { readonly calls: readonly TaskCall[]; readonly task: Task }) {
  const labels = useLabels()
  const several = calls.some(({attempt}) => attempt > 1)
  return (
    <Table aria-label={labels.t("independentAgents.calls")}>
      <TableHeader>
        <TableRow>
          <TableHead>{labels.t("independentAgents.calls.operation")}</TableHead>
          <TableHead>{labels.t("independentAgents.calls.kind")}</TableHead>
          <TableHead>{labels.t("independentAgents.calls.outcome")}</TableHead>
          <TableHead>{labels.t("independentAgents.calls.at")}</TableHead>
          {several && <TableHead>{labels.t("independentAgents.calls.attempt")}</TableHead>}
        </TableRow>
      </TableHeader>
      <TableBody>
        {calls.map((call, index) => (
          <TableRow key={index}>
            <TableCell className="font-mono text-xs">{call.operation}</TableCell>
            <TableCell>{labels.t(`independentAgents.calls.kind.${call.kind}`)}</TableCell>
            <TableCell className="whitespace-normal"><Outcome call={call} task={task}/></TableCell>
            <TableCell>{labels.formatDateTime(call.startedAt, {timeStyle: "medium", dateStyle: "short"})}</TableCell>
            {several && <TableCell>{labels.formatNumber(call.attempt)}</TableCell>}
          </TableRow>
        ))}
      </TableBody>
    </Table>
  )
}

function Outcome({call: {endedAt, errorCode, wasRefused}, task}: { readonly call: TaskCall; readonly task: Task }) {
  const labels = useLabels()
  if (has(errorCode)) {
    return (
      <span className="flex flex-wrap items-center gap-1.5">
        <Badge variant={wasRefused ? "warning" : "destructive"}>{labels.t(`independentAgents.calls.${wasRefused ? "refused" : "failed"}`)}</Badge>
        <span className="font-mono text-xs wrap-anywhere">{errorCode}</span>
      </span>
    )
  }
  if (has(endedAt)) return <Badge variant="success">{labels.t("independentAgents.calls.succeeded")}</Badge>
  // A call without an end whose task has one lost its process: nobody knows whether it was done.
  return hasEnded(task)
    ? <Badge variant="warning">{labels.t("independentAgents.calls.unknown")}</Badge>
    : <Badge variant="secondary">{labels.t("independentAgents.calls.running")}</Badge>
}

function Actions({task, onError}: { readonly task: Task; readonly onError: (error: ErrorView | undefined) => void }) {
  const client = useIndependentAgentsClient()
  const labels = useLabels()
  const {navigation} = useShell()
  const [isAsking, setAsking] = useState(false)
  const {id} = task
  const cancel = useCommand(client, "independentAgents.tasks.cancel", {
    notifyErrors: false, invalidate: ALSO, successMessage: "independentAgents.cancel.done", onError,
  })
  const repeat = useCommand(client, "independentAgents.tasks.repeat", {
    notifyErrors: false, invalidate: ALSO, successMessage: "independentAgents.repeat.done", onError,
    onSuccess: ({taskId}) => navigation.navigate("~/tasks/$taskId", {module: Modules.IndependentAgents, params: {taskId}}),
  })
  const button = (label: string, isPending: boolean, action: () => unknown) => (
    <Button type="button" size="sm" variant="outline" disabled={isPending} onClick={() => {
      onError(undefined)
      void action()
    }}>{labels.t(label)}</Button>
  )
  return (
    <>
      {!hasEnded(task) && cancel.allowed.allowed && button("independentAgents.cancel", cancel.isPending, () => cancel.submit({id}))}
      {hasEnded(task) && repeat.allowed.allowed && button("independentAgents.repeat", repeat.isPending, () => setAsking(true))}
      <ConfirmDialog
        open={isAsking} onOpenChange={setAsking}
        request={{
          title: "independentAgents.repeat.title",
          description: task.changedSomething ? "independentAgents.repeat.what.changed" : "independentAgents.repeat.what",
          confirmLabel: "independentAgents.repeat",
        }}
        onConfirm={() => repeat.submit({id})}
      />
    </>
  )
}
