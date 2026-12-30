// The agents of the application and the service accounts that can become one, and what can wake them (spec 0167, FR-049, FR-050 and
// FR-057).
import {Sparkles} from "lucide-react"
import {
  EmptyState, PageHeader, QueryState, RefreshButton, Table, TableBody, TableCell, TableHead, TableHeader, TableRow, buttonVariants,
} from "@swimmesberger/elarion-ui"
import {useOptionalContributions} from "@swimmesberger/elarion-contributions/react"
import {ShellLink, shellRecordPages, useCanCall, useLabels, useShell} from "@swimmesberger/elarion-ui-headless/react"
import {useIndependentAgentsClient} from "./generated/module-client.js"
import {Modules} from "./generated/vocabulary.js"
import {AgentBadge, LINK, Section, Time} from "./parts.js"
import {useAgents, useOccasions} from "./queries.js"
import {messageOf} from "./refusals.js"
import type {Agent, Limits} from "./types.js"
import {hears} from "./words.js"

export function AgentsPage() {
  const client = useIndependentAgentsClient()
  const labels = useLabels()
  const query = useAgents()
  const occasions = useOccasions()
  const mayListTasks = useCanCall(client, "independentAgents.tasks.list").allowed
  const mayCreate = useMayCreateAccount()
  const create = mayCreate && (
    <ShellLink module="AppPasswords" to="~/new?appPasswords=false" className={buttonVariants({size: "sm"})}>{labels.t("independentAgents.create")}</ShellLink>
  )
  return (
    <section>
      <PageHeader
        title={labels.t("independentAgents.title")} description={labels.t("independentAgents.intro")}
        actions={
          <>
            <RefreshButton fetching={query.isFetching} onClick={() => {
              void query.refetch()
              if (occasions.isFetched) void occasions.refetch()
            }}/>
            {mayListTasks && (
              <ShellLink module={Modules.IndependentAgents} to="~/tasks" className={buttonVariants({size: "sm", variant: "outline"})}>
                {labels.t("independentAgents.tasks.all")}
              </ShellLink>
            )}
            {create}
          </>
        }
      />
      <div className="flex flex-col gap-8">
        <QueryState query={query} message={messageOf}>
          {({agents, limits}) => agents.length === 0
            ? <EmptyState icon={Sparkles} title={labels.t("independentAgents.empty")} description={labels.t("independentAgents.empty.what")}/>
            : <Agents agents={agents} limits={limits}/>}
        </QueryState>
        {occasions.data !== undefined && (
          <Section title="independentAgents.occasions" description="independentAgents.occasions.what">
            {occasions.data.occasions.length === 0
              ? <p className="text-sm">{labels.t("independentAgents.occasions.none")}</p>
              : (
                <Table aria-label={labels.t("independentAgents.occasions")}>
                  <TableHeader>
                    <TableRow>
                      {(["title", "permission", "hearing"] as const).map((column) => (
                        <TableHead key={column}>{labels.t(`independentAgents.occasions.${column}`)}</TableHead>
                      ))}
                    </TableRow>
                  </TableHeader>
                  <TableBody>
                    {occasions.data.occasions.map(({name, title, permission, hearing}) => (
                      <TableRow key={name}>
                        <TableCell className="whitespace-normal" title={name}>{title}</TableCell>
                        <TableCell className="font-mono text-xs">{permission}</TableCell>
                        <TableCell>{labels.formatNumber(hearing)}</TableCell>
                      </TableRow>
                    ))}
                  </TableBody>
                </Table>
              )}
          </Section>
        )}
      </div>
    </section>
  )
}

// The page of the service accounts is of another module, which the host may not have. Its record page is there when the
// application has mounted it, and a link to a module that is not mounted fails.
function useMayCreateAccount(): boolean {
  const {capabilities} = useShell()
  const isMounted = useOptionalContributions(shellRecordPages).some(({resource}) => resource === "serviceAccounts")
  return isMounted && capabilities.hasPermission("serviceAccounts.create")
}

function Agents({agents, limits}: { readonly agents: readonly Agent[]; readonly limits: Limits }) {
  const labels = useLabels()
  return (
    <Table aria-label={labels.t("independentAgents.title")}>
      <TableHeader>
        <TableRow>
          {(["name", "state", "hears", "nextRunAt", "tasks", "now"] as const).map((column) => (
            <TableHead key={column}>{labels.t(`independentAgents.column.${column}`)}</TableHead>
          ))}
        </TableRow>
      </TableHeader>
      <TableBody>
        {agents.map((agent) => (
          <TableRow key={agent.serviceAccountId}>
            <TableCell className="max-w-sm whitespace-normal wrap-anywhere">
              <ShellLink
                module={Modules.IndependentAgents} to="~/$accountId" params={{accountId: agent.serviceAccountId}} className={`font-medium ${LINK}`}
              >{agent.name}</ShellLink>
              <span className="block text-muted-foreground">{agent.description}</span>
            </TableCell>
            <TableCell><AgentBadge agent={agent}/></TableCell>
            <TableCell className="max-w-xs whitespace-normal">
              {agent.occasions.filter(hears).map(({title}) => title).join(", ") || labels.t("independentAgents.none")}
            </TableCell>
            <TableCell><Time value={agent.nextRunAt}/></TableCell>
            <TableCell>{ofLimit(labels, agent, limits)}</TableCell>
            <TableCell>
              {labels.t("independentAgents.now", {running: labels.formatNumber(agent.runningTasks), waiting: labels.formatNumber(agent.waitingTasks)})}
            </TableCell>
          </TableRow>
        ))}
      </TableBody>
    </Table>
  )
}

/** How many tasks an agent started in 24 hours, beside how many it may. */
export function ofLimit(labels: ReturnType<typeof useLabels>, {tasksStartedInDay}: Agent, {tasksPerDay}: Limits): string {
  return labels.t("independentAgents.ofLimit", {count: labels.formatNumber(tasksStartedInDay), limit: labels.formatNumber(tasksPerDay)})
}
