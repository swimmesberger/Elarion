// The module's route factory (ADR-0165): the application chooses the parent and, if it must, the path; the module
// owns everything below. Generic in both, so the routes it returns carry the application's types: the application's
// typed links reach `/help/$topic` like any route of its own. The top route carries the module's name, by which the
// application's moduleMounts(router) finds where it hangs (ADR-0201). The pages are lazy, the module's own chunk.
import {createRoute, lazyRouteComponent, type AnyRoute} from "@tanstack/react-router"
import type {RouteFactory} from "@swimmesberger/elarion-contributions/tanstack-router"

export function routes<TParent extends AnyRoute, const TPath extends string = "help">(
  parent: TParent,
  path: TPath = "help" as TPath
) {
  const help = createRoute({getParentRoute: () => parent, path, staticData: {elarion: {module: "Help"}}})
  const topics = createRoute({
    getParentRoute: () => help,
    path: "/",
    component: lazyRouteComponent(() => import("./HelpPages.js"), "TopicsPage"),
  })
  const topic = createRoute({
    getParentRoute: () => help,
    path: "$topic",
    component: lazyRouteComponent(() => import("./HelpPages.js"), "TopicPage"),
  })
  return [help.addChildren([topics, topic])] as const
}

routes satisfies RouteFactory
