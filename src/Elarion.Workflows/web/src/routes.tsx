// The module's route factory (ADR-0165): the application chooses the parent and, if it must, the path; the module owns
// everything below. Generic in both, so the routes keep the application's types. The top route carries the module's name,
// by which the application's moduleMounts(router) finds where it hangs (ADR-0201). Each page is guarded by the capability it
// reads (a UX projection; the operations enforce their permissions) and is a chunk of its own.
import {lazy} from "react"
import {createRoute, type AnyRoute} from "@tanstack/react-router"
import {createRouteFactoryGuards, type RouteFactory} from "@swimmesberger/elarion-contributions/tanstack-router"
import {toAddress} from "./address.js"
import {Modules, Permissions, type ModuleVocabulary} from "./generated/vocabulary.js"

const {redirectUnless} = createRouteFactoryGuards<ModuleVocabulary>()

const WorkflowsPage = lazy(() => import("./WorkflowsPage.js").then((m) => ({default: m.WorkflowsPage})))
const RunsPage = lazy(() => import("./RunsPage.js").then((m) => ({default: m.RunsPage})))
const RunPage = lazy(() => import("./RunPage.js").then((m) => ({default: m.RunPage})))

export function routes<TParent extends AnyRoute, const TPath extends string = "workflows">(
  parent: TParent,
  path: TPath = "workflows" as TPath
) {
  const workflows = createRoute({
    getParentRoute: () => parent,
    path,
    staticData: {elarion: {module: Modules.Workflows}},
    beforeLoad: redirectUnless({module: Modules.Workflows}, "/"),
  })
  const home = createRoute({
    getParentRoute: () => workflows,
    path: "/",
    beforeLoad: redirectUnless({permission: Permissions.workflows.list}, "/"),
    component: () => <WorkflowsPage/>,
  })
  const runs = createRoute({
    getParentRoute: () => workflows,
    path: "runs",
    validateSearch: toAddress,
    beforeLoad: redirectUnless({permission: Permissions["workflows.runs"].list}, "/"),
    component: function RunsRoute() {
      const address = runs.useSearch()
      const navigate = runs.useNavigate()
      return <RunsPage address={address} onAddress={(next) => void navigate({search: next as never})}/>
    },
  })
  const run = createRoute({
    getParentRoute: () => workflows,
    path: "runs/$runId",
    params: {parse: (params: { runId: string }) => ({runId: params.runId})},
    beforeLoad: redirectUnless({permission: Permissions["workflows.runs"].get}, "/"),
    component: function RunRoute() {
      const {runId} = run.useParams()
      return <RunPage key={runId} runId={runId}/>
    },
  })
  return [workflows.addChildren([home, runs, run])] as const
}

routes satisfies RouteFactory
