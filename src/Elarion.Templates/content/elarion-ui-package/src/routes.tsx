// The module's route factory: the application chooses the parent its pages hang under and, if it must, the path; the
// module owns everything below. Generic in both, so the application's route tree keeps the types of the module's routes.
// The top route carries the module's name, by which the application finds where it mounted the module, so the module's
// navigation ("~/") and links into it from other modules follow the mount. Inside the module, link relative to its own
// routes ("./$itemId", ".."); a link to another module's page goes through that module's link component.
//
// A page with params gets them from its route's component as typed props, so the page itself does not read the router:
//   component: () => <ItemPage itemId={item.useParams().itemId} />
import {lazy} from "react"
import {createRoute, type AnyRoute} from "@tanstack/react-router"
import type {RouteFactory} from "@swimmesberger/elarion-contributions/tanstack-router"
import {Modules} from "./generated/vocabulary.js"
import {redirectUnless} from "./kit.js"

// The page is lazy: the module's own chunk, loaded when the route is first visited.
const TemplateModulePage = lazy(() => import("./TemplateModulePage.js").then((m) => ({default: m.TemplateModulePage})))

export function routes<TParent extends AnyRoute, const TPath extends string = "template-module">(
  parent: TParent,
  path: TPath = "template-module" as TPath
) {
  const module = createRoute({
    getParentRoute: () => parent,
    path,
    staticData: {elarion: {module: Modules.TemplateModule}},
    // Switched off with the backend module. UX only: the operations authorize every call.
    beforeLoad: redirectUnless({module: Modules.TemplateModule}, "/"),
  })
  const index = createRoute({getParentRoute: () => module, path: "/", component: TemplateModulePage})
  return [module.addChildren([index])] as const
}

routes satisfies RouteFactory
