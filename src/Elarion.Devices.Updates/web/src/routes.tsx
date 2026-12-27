// The module's route factory (ADR-0165): the application chooses the parent and, if it must, the path; the module owns
// everything below. Generic in both, so the routes keep the application's types. The top route carries the module's name,
// by which the application's moduleMounts(router) finds where it hangs (ADR-0201). The page is guarded by the capability it
// reads (a UX projection; the operations enforce their permissions) and is a chunk of its own.
import {lazy} from "react"
import {createRoute, type AnyRoute} from "@tanstack/react-router"
import {createRouteFactoryGuards, type RouteFactory} from "@swimmesberger/elarion-contributions/tanstack-router"
import {Modules, Permissions, type ModuleVocabulary} from "./generated/vocabulary.js"

const {redirectUnless} = createRouteFactoryGuards<ModuleVocabulary>()

const UpdatesPage = lazy(() => import("./UpdatesPage.js").then((m) => ({default: m.UpdatesPage})))

export function routes<TParent extends AnyRoute, const TPath extends string = "device-updates">(
  parent: TParent,
  path: TPath = "device-updates" as TPath
) {
  const updates = createRoute({
    getParentRoute: () => parent,
    path,
    staticData: {elarion: {module: Modules.DeviceUpdates}},
    beforeLoad: redirectUnless({module: Modules.DeviceUpdates}, "/"),
  })
  const home = createRoute({
    getParentRoute: () => updates,
    path: "/",
    beforeLoad: redirectUnless({permission: Permissions["deviceUpdates.rollouts"].list}, "/"),
    component: () => <UpdatesPage/>,
  })
  return [updates.addChildren([home])] as const
}

routes satisfies RouteFactory
