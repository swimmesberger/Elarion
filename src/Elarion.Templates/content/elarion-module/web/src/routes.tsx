import { createRoute, type AnyRoute } from "@tanstack/react-router"
import type { RouteFactory } from "@swimmesberger/elarion-contributions/tanstack-router"
import { Modules } from "./generated/vocabulary.js"

// The module's route factory: the application chooses the parent its pages hang under and, if it must, the path.
// Generic in both, so the application's route tree keeps the types of the module's routes. Inside the module, link
// relative to its own routes ("./$itemId", ".."); a link to another module goes through the shell's navigation. The top
// route carries the module's name, by which the application finds where it hangs, so the module's navigation ("~/")
// follows it.
export function routes<TParent extends AnyRoute, const TPath extends string = "template-module">(
  parent: TParent,
  path: TPath = "template-module" as TPath
) {
  const module = createRoute({ getParentRoute: () => parent, path, staticData: { elarion: { module: Modules.TemplateModule } } })
  const items = createRoute({ getParentRoute: () => module, path: "/", component: ItemsPage })
  return [module.addChildren([items])] as const
}

routes satisfies RouteFactory

function ItemsPage() {
  return <h1>TemplateModule</h1>
}
