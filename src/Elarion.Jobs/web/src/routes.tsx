// The module's route factory (ADR-0165, FR-030): the application chooses the parent and, if it must, the path; the
// module owns everything below. Generic in both, so the routes keep the application's types. The top route carries the
// module's name, by which the application's moduleMounts(router) finds where it hangs (ADR-0201). Each route is guarded
// by the capability its page reads (a UX projection; the operations enforce their permissions), and each page is
// lazy, the module's own chunk.
import {lazy} from "react"
import {createRoute, type AnyRoute} from "@tanstack/react-router"
import {createRouteFactoryGuards, type RouteFactory} from "@swimmesberger/elarion-contributions/tanstack-router"
import {toAddress} from "./filter.js"
import {Modules, Permissions, type ModuleVocabulary} from "./generated/vocabulary.js"

const {redirectUnless} = createRouteFactoryGuards<ModuleVocabulary>()

const DeadMessagesPage = lazy(() => import("./DeadMessagesPage.js").then((m) => ({default: m.DeadMessagesPage})))
const JobsHome = lazy(() => import("./JobsHome.js").then((m) => ({default: m.JobsHome})))
const JobPage = lazy(() => import("./JobPage.js").then((m) => ({default: m.JobPage})))
const QueuesPage = lazy(() => import("./QueuesPage.js").then((m) => ({default: m.QueuesPage})))
const SchedulesPage = lazy(() => import("./SchedulesPage.js").then((m) => ({default: m.SchedulesPage})))

export function routes<TParent extends AnyRoute, const TPath extends string = "jobs">(
  parent: TParent,
  path: TPath = "jobs" as TPath
) {
  const jobs = createRoute({
    getParentRoute: () => parent,
    path,
    staticData: {elarion: {module: Modules.Jobs}},
    beforeLoad: redirectUnless({module: Modules.Jobs}, "/"),
  })
  const home = createRoute({
    getParentRoute: () => jobs,
    path: "/",
    validateSearch: toAddress,
    component: function JobsRoute() {
      return <JobsHome address={home.useSearch()}/>
    },
  })
  const queues = createRoute({
    getParentRoute: () => jobs,
    path: "queues",
    beforeLoad: redirectUnless({permission: Permissions["jobs.queues"].list}, "/"),
    component: () => <QueuesPage/>,
  })
  const schedules = createRoute({
    getParentRoute: () => jobs,
    path: "schedules",
    beforeLoad: redirectUnless({permission: Permissions["jobs.schedules"].list}, "/"),
    component: () => <SchedulesPage/>,
  })
  const deadMessages = createRoute({
    getParentRoute: () => jobs,
    path: "dead-messages",
    beforeLoad: redirectUnless({permission: Permissions["jobs.deadMessages"].list}, "/"),
    component: () => <DeadMessagesPage/>,
  })
  const job = createRoute({
    getParentRoute: () => jobs,
    path: "$jobId",
    params: {parse: (params: { jobId: string }) => ({jobId: params.jobId})},
    beforeLoad: redirectUnless({permission: Permissions.jobs.get}, "/"),
    component: function JobRoute() {
      const {jobId} = job.useParams()
      return <JobPage jobId={jobId}/>
    },
  })
  return [jobs.addChildren([home, queues, schedules, deadMessages, job])] as const
}

routes satisfies RouteFactory
