// The module's route factory (ADR-0165): the application chooses the parent and, if it must, the path. The route carries the
// module's name, by which the application's moduleMounts(router) finds where it hangs (ADR-0201). It is guarded by the
// capability it reads (a UX projection; the operations enforce their permissions), and the page is a chunk of its own.
import {lazy} from "react"
import {createRoute, type AnyRoute} from "@tanstack/react-router"
import {createRouteFactoryGuards, type RouteFactory} from "@swimmesberger/elarion-contributions/tanstack-router"
import {Modules, Permissions, type ModuleVocabulary} from "./generated/vocabulary.js"

const {redirectUnless} = createRouteFactoryGuards<ModuleVocabulary>()

const TenantsPage = lazy(() => import("./TenantsPage.js").then((m) => ({default: m.TenantsPage})))

export function routes<TParent extends AnyRoute, const TPath extends string = "tenants">(
  parent: TParent,
  path: TPath = "tenants" as TPath
) {
  const tenants = createRoute({
    getParentRoute: () => parent,
    path,
    staticData: {elarion: {module: Modules.Tenants}},
    beforeLoad: redirectUnless({module: Modules.Tenants, permission: Permissions.tenants.list}, "/"),
  })
  const home = createRoute({getParentRoute: () => tenants, path: "/", component: TenantsPage})
  return [tenants.addChildren([home])] as const
}

routes satisfies RouteFactory
