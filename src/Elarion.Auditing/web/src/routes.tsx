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

const TrailPage = lazy(() => import("./TrailPage.js").then((m) => ({default: m.TrailPage})))
const EntryPage = lazy(() => import("./EntryPage.js").then((m) => ({default: m.EntryPage})))

export function routes<TParent extends AnyRoute, const TPath extends string = "audit-trail">(
  parent: TParent,
  path: TPath = "audit-trail" as TPath
) {
  const trail = createRoute({
    getParentRoute: () => parent,
    path,
    staticData: {elarion: {module: Modules.AuditTrail}},
    beforeLoad: redirectUnless({module: Modules.AuditTrail}, "/"),
  })
  const home = createRoute({
    getParentRoute: () => trail,
    path: "/",
    validateSearch: toAddress,
    beforeLoad: redirectUnless({permission: Permissions.auditTrail.list}, "/"),
    component: function TrailRoute() {
      const address = home.useSearch()
      const navigate = home.useNavigate()
      return <TrailPage address={address} onAddress={(next) => void navigate({search: next as never})}/>
    },
  })
  const entry = createRoute({
    getParentRoute: () => trail,
    path: "$entryId",
    params: {parse: (params: { entryId: string }) => ({entryId: params.entryId})},
    beforeLoad: redirectUnless({permission: Permissions.auditTrail.get}, "/"),
    component: function EntryRoute() {
      const {entryId} = entry.useParams()
      return <EntryPage entryId={entryId}/>
    },
  })
  return [trail.addChildren([home, entry])] as const
}

routes satisfies RouteFactory
