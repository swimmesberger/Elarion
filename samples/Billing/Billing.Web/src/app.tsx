// The composition root. Every module's user interface is a UI package (ADR-0214): the application's own modules keep
// theirs in their module folders (Billing.Application/Modules/*/web), a packaged module ships its own. Manifests are
// DISCOVERED: the Elarion Vite plugin's virtual module finds every UI package among the dependencies (ADR-0165), so a
// new contribution, sidebar item or route-less module needs no edit here. Routes are REGISTERED: one typed line per
// module, its route factory called with the parent its routes hang under, the same grain as a backend host adding a
// ProjectReference, because a discovered route tree types as AnyRoute[], which degrades `Link to`, `useLoaderData`
// and `useParams` to untyped fallbacks app-wide. (A team that prefers zero-edit route discovery can compose
// uiModules.flatMap((m) => m.routes(rootRoute)) and register the router as AnyRouter instead; the tradeoff is
// documented in the frontend-modules concept doc.)
import {createRoute, createRouter} from "@tanstack/react-router"
import {routes as help} from "@billing-sample/help"
import {routes as timeTracking} from "@acme/time-tracking"
// The operator modules ship with Elarion's packages: their pages, mounted like those of any packaged module.
import {routes as auditTrail} from "@swimmesberger/elarion-audit-trail"
import {routes as jobs} from "@swimmesberger/elarion-jobs"
import {routes as settings} from "@swimmesberger/elarion-settings"
import {routes as workflows} from "@swimmesberger/elarion-workflows"
import {routes as clients} from "@billing/clients"
import {routes as invoicing} from "@billing/invoicing"
import type {ModuleManifest} from "@swimmesberger/elarion-contributions"
import {uiModules} from "virtual:elarion-ui-modules"
import {HomePage} from "@/platform/HomePage"
import {rootRoute} from "@/platform/router"

// Every manifest the registry resolves, each typed against its own module's vocabulary, which the default vocabulary
// takes, so all share one list.
export const manifests: ReadonlyArray<ModuleManifest> = uiModules.map((module) => module.manifest)

const indexRoute = createRoute({
  getParentRoute: () => rootRoute,
  path: "/",
  component: HomePage,
})

const routeTree = rootRoute.addChildren([
  indexRoute, ...clients(rootRoute), ...invoicing(rootRoute), ...help(rootRoute), ...timeTracking(rootRoute), ...jobs(rootRoute),
  ...auditTrail(rootRoute), ...settings(rootRoute), ...workflows(rootRoute),
])

export const router = createRouter({
  routeTree,
  // The capability snapshot is loaded asynchronously at boot and supplied by <RouterProvider context=…>.
  context: {caps: undefined!},
})

declare module "@tanstack/react-router" {
  interface Register {
    router: typeof router
  }
}
