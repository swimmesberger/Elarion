// The module's route factory (ADR-0165): the application chooses the parent and, if it must, the path; the module owns
// everything below. Generic in both, so the routes keep the application's types. The top route carries the module's
// name, by which the application's moduleMounts(router) finds where it hangs (ADR-0201). The page is lazy, the
// module's own chunk.
import {createRoute, lazyRouteComponent, type AnyRoute} from "@tanstack/react-router"
import type {RouteFactory} from "@swimmesberger/elarion-contributions/tanstack-router"
import {Modules} from "./generated/vocabulary.js"

export function routes<TParent extends AnyRoute, const TPath extends string = "time">(
  parent: TParent,
  path: TPath = "time" as TPath
) {
  const time = createRoute({getParentRoute: () => parent, path, staticData: {elarion: {module: Modules.TimeTracking}}})
  const entries = createRoute({
    getParentRoute: () => time,
    path: "/",
    component: lazyRouteComponent(() => import("./TimePage.js"), "TimePage"),
  })
  return [time.addChildren([entries])] as const
}

routes satisfies RouteFactory
