// The composition root. Manifests are DISCOVERED — the import.meta.glob below finds this app's own modules, and the
// Elarion Vite plugin's virtual module finds the packaged UI modules among its dependencies (ADR-0165) — so a new
// contribution, sidebar item, route-less module or added module package needs no edit here. Routes are REGISTERED —
// one typed line per route-owning module in addChildren, the same grain as a backend host adding a ProjectReference —
// because a glob-composed route tree types as AnyRoute[], which silently degrades `Link to`, `useLoaderData`, and
// `useParams` to untyped fallbacks app-wide. A packaged module's line calls its route factory with the parent its
// routes hang under. (A team that prefers zero-edit route discovery can compose
// appModules.flatMap((m) => m.routes) and uiModules.flatMap((m) => m.routes(rootRoute)) and register the router as
// AnyRouter instead — the tradeoff is documented in the frontend-modules concept doc.)
import {createRoute, createRouter} from "@tanstack/react-router"
import {routes as help} from "@billing-sample/help"
import {routes as timeTracking} from "@acme/time-tracking"
import type {ModuleManifest} from "@swimmesberger/elarion-contributions"
import {uiModules} from "virtual:elarion-ui-modules"
import clients from "@/modules/clients"
import invoicing from "@/modules/invoicing"
import {HomePage} from "@/platform/HomePage"
import type {AppModule} from "@/platform/modules"
import {rootRoute} from "@/platform/router"

// Vite expands the glob at build time into static imports, so manifest discovery stays compile-time,
// bundled, and deterministic (keys come back sorted).
const discovered = import.meta.glob<AppModule>("./modules/*/index.ts", {
  eager: true,
  import: "default",
})
export const appModules: ReadonlyArray<AppModule> = Object.values(discovered)

// Every manifest the registry resolves: this app's modules, then the packaged ones. A packaged module's manifest is
// typed against its own vocabulary, which the default vocabulary takes, so both kinds share one list.
export const manifests: ReadonlyArray<ModuleManifest> = [
  ...appModules.map((module) => module.manifest),
  ...uiModules.map((module) => module.manifest),
]

const indexRoute = createRoute({
  getParentRoute: () => rootRoute,
  path: "/",
  component: HomePage,
})

const routeTree = rootRoute.addChildren([indexRoute, ...clients.routes, ...invoicing.routes, ...help(rootRoute), ...timeTracking(rootRoute)])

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
