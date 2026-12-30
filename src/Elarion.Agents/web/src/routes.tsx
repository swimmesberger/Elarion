// The module's route factory (ADR-0165): the application chooses the parent and, if it must, the path; the module owns
// everything below. The top route carries the module's name, by which the application's moduleMounts(router) finds where it hangs
// (ADR-0201). Each page is guarded by the capability it reads (a UX projection; the operations enforce their permissions) and is
// a chunk of its own.
import {lazy} from "react"
import {createRoute, type AnyRoute} from "@tanstack/react-router"
import {createRouteFactoryGuards, type RouteFactory} from "@swimmesberger/elarion-contributions/tanstack-router"
import {toAddress} from "./address.js"
import {Modules, Permissions, type ModuleVocabulary} from "./generated/vocabulary.js"

const {redirectUnless} = createRouteFactoryGuards<ModuleVocabulary>()

const AgentsPage = lazy(() => import("./AgentsPage.js").then((m) => ({default: m.AgentsPage})))
const AgentPage = lazy(() => import("./AgentPage.js").then((m) => ({default: m.AgentPage})))
const TasksPage = lazy(() => import("./TasksPage.js").then((m) => ({default: m.TasksPage})))
const TaskPage = lazy(() => import("./TaskPage.js").then((m) => ({default: m.TaskPage})))

export function routes<TParent extends AnyRoute, const TPath extends string = "independent-agents">(
  parent: TParent,
  path: TPath = "independent-agents" as TPath
) {
  const agents = createRoute({
    getParentRoute: () => parent,
    path,
    staticData: {elarion: {module: Modules.IndependentAgents}},
    beforeLoad: redirectUnless({module: Modules.IndependentAgents}, "/"),
  })
  const home = createRoute({
    getParentRoute: () => agents,
    path: "/",
    beforeLoad: redirectUnless({permission: Permissions.independentAgents.list}, "/"),
    component: AgentsPage,
  })
  const tasks = createRoute({
    getParentRoute: () => agents,
    path: "tasks",
    validateSearch: toAddress,
    beforeLoad: redirectUnless({permission: Permissions["independentAgents.tasks"].list}, "/"),
    component: function TasksRoute() {
      const address = tasks.useSearch()
      const navigate = tasks.useNavigate()
      return <TasksPage address={address} onAddress={(next) => void navigate({search: next as never})}/>
    },
  })
  const task = createRoute({
    getParentRoute: () => agents,
    path: "tasks/$taskId",
    beforeLoad: redirectUnless({permission: Permissions["independentAgents.tasks"].get}, "/"),
    params: {parse: (params: { taskId: string }) => ({taskId: params.taskId})},
    component: function TaskRoute() {
      const {taskId} = task.useParams()
      return <TaskPage key={taskId} id={taskId}/>
    },
  })
  const agent = createRoute({
    getParentRoute: () => agents,
    path: "$accountId",
    beforeLoad: redirectUnless({permission: Permissions.independentAgents.list}, "/"),
    params: {parse: (params: { accountId: string }) => ({accountId: params.accountId})},
    component: function AgentRoute() {
      const {accountId} = agent.useParams()
      return <AgentPage key={accountId} id={accountId}/>
    },
  })
  return [agents.addChildren([home, tasks, task, agent])] as const
}

routes satisfies RouteFactory
