// One agent: its instructions, what wakes it, what it may call and what it did, and what a person does to it (spec 0167, FR-044 to
// FR-049 and FR-057).
import {useState} from "react"
import {Button, Badge, ConfirmDialog, EmptyState, ErrorState, Fact, Facts, PageHeader, QueryState, RefreshButton, RelatedLinks} from "@swimmesberger/elarion-ui"
import type {ErrorView} from "@swimmesberger/elarion-ui-headless"
import {RecordLink, ShellLink, useCanCall, useCommand, useLabels, useShell} from "@swimmesberger/elarion-ui-headless/react"
import {ofLimit} from "./AgentsPage.js"
import {useIndependentAgentsClient} from "./generated/module-client.js"
import {Modules} from "./generated/vocabulary.js"
import {AgentBadge, BackToAgents, LINK, PlainText, Section, Time} from "./parts.js"
import {PurposeForm} from "./PurposeForm.js"
import {ALSO, useAgents} from "./queries.js"
import {messageOf} from "./refusals.js"
import {TasksTable} from "./TasksTable.js"
import type {Agent, Limits} from "./types.js"
import {has, hears, stateOf} from "./words.js"

export function AgentPage({id}: { readonly id: string }) {
  const labels = useLabels()
  const [changing, setChanging] = useState(false)
  const [error, setError] = useState<ErrorView | undefined>(undefined)
  const query = useAgents()
  const agent = query.data?.agents.find(({serviceAccountId}) => serviceAccountId === id)
  return (
    <section>
      <PageHeader
        back={<BackToAgents/>}
        title={agent?.name ?? labels.t("independentAgents.agent")}
        status={agent !== undefined && <AgentBadge agent={agent}/>}
        description={agent?.description}
        actions={!changing && (
          <>
            <RefreshButton fetching={query.isFetching} onClick={() => void query.refetch()}/>
            {agent !== undefined && <Actions agent={agent} onChange={() => setChanging(true)} onError={setError}/>}
          </>
        )}
      />
      {error !== undefined && <ErrorState compact error={error} message={messageOf(error)} className="mb-3"/>}
      <QueryState query={query} message={messageOf}>
        {({limits}) => {
          if (agent === undefined) {
            return (
              <EmptyState
                title={labels.t("independentAgents.notAnAgent")} description={labels.t("independentAgents.notAnAgent.what")}
              />
            )
          }
          return changing
            ? <PurposeForm agent={agent} limits={limits} onDone={() => setChanging(false)} onReload={() => {
                setChanging(false)
                void query.refetch()
              }}/>
            : <Details agent={agent} limits={limits}/>
        }}
      </QueryState>
    </section>
  )
}

function Details({agent, limits}: { readonly agent: Agent; readonly limits: Limits }) {
  const client = useIndependentAgentsClient()
  const labels = useLabels()
  const mayListTasks = useCanCall(client, "independentAgents.tasks.list").allowed
  const {serviceAccountId: id, hindrance, responsibleUserId, onSince, schedule, nextRunAt, instructions, operations} = agent
  return (
    <div className="flex flex-col gap-6">
      <Facts>
        {has(hindrance) && <Fact label="independentAgents.hindrance">{labels.t(`independentAgents.hindrance.${hindrance}`)}</Fact>}
        <Fact label="independentAgents.account"><RecordLink resource="serviceAccounts" id={id} className={LINK}>{agent.name}</RecordLink></Fact>
        {has(responsibleUserId) && <Fact label="independentAgents.responsible">{responsibleUserId}</Fact>}
        {has(onSince) && <Fact label="independentAgents.onSince"><Time value={onSince}/></Fact>}
        <Fact label="independentAgents.schedule">
          {has(schedule)
            ? <><span className="font-mono text-xs">{schedule.cron}</span> ({schedule.timeZone})</>
            : labels.t("independentAgents.schedule.none")}
        </Fact>
        {has(nextRunAt) && <Fact label="independentAgents.column.nextRunAt"><Time value={nextRunAt}/></Fact>}
        <Fact label="independentAgents.column.tasks">{ofLimit(labels, agent, limits)}</Fact>
      </Facts>
      <RelatedLinks resource="independentAgents" id={id}/>
      <Section title="independentAgents.instructions">
        {instructions === ""
          ? <p className="text-sm">{labels.t("independentAgents.instructions.none")}</p>
          : <PlainText>{instructions}</PlainText>}
      </Section>
      <Section title="independentAgents.hears" description="independentAgents.hears.what"><Hears agent={agent}/></Section>
      <Section title="independentAgents.operations" description="independentAgents.operations.what">
        {operations.length === 0
          ? <p className="text-sm">{labels.t("independentAgents.operations.none")}</p>
          : <ul className="flex flex-wrap gap-1.5">{operations.map((name) => <li key={name}><Badge variant="secondary" className="font-mono">{name}</Badge></li>)}</ul>}
      </Section>
      {mayListTasks && (
        <Section title="independentAgents.tasks">
          <TasksTable filter={{serviceAccountId: id}} of="agent" empty="independentAgents.tasks.none"/>
          <ShellLink module={Modules.IndependentAgents} to={`~/tasks?agent=${encodeURIComponent(id)}`} className={`self-start text-sm ${LINK}`}>
            {labels.t("independentAgents.tasks.filter")}
          </ShellLink>
        </Section>
      )}
    </div>
  )
}

function Hears({agent: {occasions}}: { readonly agent: Agent }) {
  const labels = useLabels()
  if (occasions.length === 0) return <p className="text-sm">{labels.t("independentAgents.occasions.none")}</p>
  return (
    <ul className="flex flex-col gap-1 text-sm">
      {occasions.map((occasion) => (
        <li key={occasion.name} className={hears(occasion) ? undefined : "text-muted-foreground"}>
          {occasion.title}
          {!occasion.holdsPermission && ` – ${labels.t("independentAgents.hears.notHeld", {permission: occasion.permission})}`}
          {occasion.holdsPermission && occasion.isMuted && ` – ${labels.t("independentAgents.hears.muted")}`}
        </li>
      ))}
    </ul>
  )
}

function Actions({agent, onChange, onError}: {
  readonly agent: Agent
  readonly onChange: () => void
  readonly onError: (error: ErrorView | undefined) => void
}) {
  const client = useIndependentAgentsClient()
  const labels = useLabels()
  const {navigation} = useShell()
  const [asking, setAsking] = useState<"turnOn" | "turnOff" | undefined>(undefined)
  const {serviceAccountId, name, isOn} = agent
  const state = stateOf(agent)
  const mayUpdate = useCanCall(client, "independentAgents.update").allowed
  const mayGetTask = useCanCall(client, "independentAgents.tasks.get").allowed
  const turnOn = useCommand(client, "independentAgents.turnOn", {
    notifyErrors: false, invalidate: ALSO, successMessage: labels.t("independentAgents.turnOn.done", {name}), onError,
  })
  const turnOff = useCommand(client, "independentAgents.turnOff", {
    notifyErrors: false, invalidate: ALSO, successMessage: labels.t("independentAgents.turnOff.done", {name}), onError,
  })
  const runNow = useCommand(client, "independentAgents.runNow", {
    notifyErrors: false, invalidate: ALSO, successMessage: "independentAgents.runNow.done", onError,
    onSuccess: ({taskId}) => {
      if (mayGetTask) navigation.navigate("~/tasks/$taskId", {module: Modules.IndependentAgents, params: {taskId}})
    },
  })
  const isPending = [turnOn, turnOff, runNow].some((command) => command.isPending)
  const button = (label: string, action: () => unknown) => (
    <Button type="button" size="sm" variant="outline" disabled={isPending} onClick={() => {
      onError(undefined)
      void action()
    }}>{labels.t(label)}</Button>
  )
  const confirm = (what: "turnOn" | "turnOff", command: typeof turnOn | typeof turnOff) => (
    <ConfirmDialog
      open={asking === what} onOpenChange={(open) => setAsking(open ? what : undefined)}
      request={{
        title: labels.t(`independentAgents.${what}.title`, {name}), description: `independentAgents.${what}.what`, confirmLabel: `independentAgents.${what}`,
      }}
      onConfirm={() => command.submit({serviceAccountId})}
    />
  )
  return (
    <>
      {mayUpdate && button(state === "NotSetUp" ? "independentAgents.setUp" : "independentAgents.change", onChange)}
      {state === "Running" && runNow.allowed.allowed && button("independentAgents.runNow", () => runNow.submit({serviceAccountId}))}
      {isOn
        ? turnOff.allowed.allowed && button("independentAgents.turnOff", () => setAsking("turnOff"))
        : state !== "NotSetUp" && turnOn.allowed.allowed && button("independentAgents.turnOn", () => setAsking("turnOn"))}
      {confirm("turnOn", turnOn)}
      {confirm("turnOff", turnOff)}
    </>
  )
}
