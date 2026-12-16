// The module's route factory (ADR-0165, ADR-0214): the application chooses the parent and the path. The detail route
// parses its params, and its component, written here where the route is in scope, hands them to the lazy page as
// typed props.
import {lazy} from "react"
import {createRoute, type AnyRoute} from "@tanstack/react-router"
import type {RouteFactory} from "@swimmesberger/elarion-contributions/tanstack-router"
import {Modules, Permissions} from "./generated/vocabulary.js"
import {redirectUnless} from "./kit.js"

const ClientsPage = lazy(() => import("./ClientsPage.js").then((m) => ({default: m.ClientsPage})))
const ClientDetailPage = lazy(() => import("./ClientDetailPage.js").then((m) => ({default: m.ClientDetailPage})))

export function routes<TParent extends AnyRoute, const TPath extends string = "clients">(
  parent: TParent,
  path: TPath = "clients" as TPath
) {
  const clients = createRoute({
    getParentRoute: () => parent,
    path,
    staticData: {elarion: {module: Modules.Clients}},
    beforeLoad: redirectUnless({module: Modules.Clients, permission: Permissions.clients.list}, "/"),
  })
  const list = createRoute({getParentRoute: () => clients, path: "/", component: () => <ClientsPage/>})
  const detail = createRoute({
    getParentRoute: () => clients,
    path: "$clientId",
    params: {parse: (params: { clientId: string }) => ({clientId: params.clientId})},
    component: function ClientDetailRoute() {
      const {clientId} = detail.useParams()
      return <ClientDetailPage clientId={clientId}/>
    },
  })
  return [clients.addChildren([list, detail])] as const
}

routes satisfies RouteFactory
