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
  const list = createRoute({
    getParentRoute: () => invoices,
    path: "/",
    // A hit of the shell's search names one invoice by its number. The router reads a text of digits as a number.
    validateSearch: ({number}: Record<string, unknown>): { readonly number?: string } =>
      typeof number === "string" || typeof number === "number" ? {number: String(number)} : {},
    component: function InvoicesRoute() {
      const {number} = list.useSearch()
      const navigate = list.useNavigate()
      return <InvoicesPage number={number} onShowAll={() => void navigate({search: {} as never})}/>
    },
  })
  return [invoices.addChildren([list])] as const
}

routes satisfies RouteFactory
