// The module's route factory (ADR-0165, ADR-0214). The route-level mirror of the navigation item's `when`: a deep
// link into a hidden module bounces home. UX only: the operations still enforce their permission.
import {lazy} from "react"
import {createRoute, type AnyRoute} from "@tanstack/react-router"
import type {RouteFactory} from "@swimmesberger/elarion-contributions/tanstack-router"
import {Modules, Permissions} from "./generated/vocabulary.js"
import {redirectUnless} from "./kit.js"

const InvoicesPage = lazy(() => import("./InvoicesPage.js").then((m) => ({default: m.InvoicesPage})))

export function routes<TParent extends AnyRoute, const TPath extends string = "invoices">(
  parent: TParent,
  path: TPath = "invoices" as TPath
) {
  const invoices = createRoute({
    getParentRoute: () => parent,
    path,
    staticData: {elarion: {module: Modules.Invoicing}},
    beforeLoad: redirectUnless({module: Modules.Invoicing, permission: Permissions.invoices.list}, "/"),
  })
  const list = createRoute({getParentRoute: () => invoices, path: "/", component: () => <InvoicesPage/>})
  return [invoices.addChildren([list])] as const
}

routes satisfies RouteFactory
