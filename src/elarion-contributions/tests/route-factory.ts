// The compile-time contract of the route factory convention (ADR-0165): checked by `npm run typecheck` (and `npm
// test`), never executed. A packaged module's factory, written generic in the parent and the path, hands the
// application routes that carry its types: the ids, the full paths and the params of the module's pages, under the
// parent and at the path the application chose.
/// <reference path="../vite-client.d.ts" />
import {createRootRoute, createRootRouteWithContext, createRoute, createRouter, type AnyRoute, type RouteById, type RouteIds} from "@tanstack/react-router"
import {uiModules} from "virtual:elarion-ui-modules"
import {
  createContributionKit,
  createContributionRegistry,
  createStaticCapabilities,
  type CapabilityReader,
  type ModuleManifest,
  type PackagedUiModule,
} from "../src/index.js"
import {createRouteFactoryGuards, moduleMounts, type RouteFactory} from "../src/tanstack-router.js"

type Expect<T extends true> = T
type Equal<A, B> = (<T>() => T extends A ? 1 : 2) extends <T>() => T extends B ? 1 : 2 ? true : false
// Assignable both ways: the router spells a merged object as an intersection, which `Equal` tells apart.
type Same<A, B> = [A] extends [B] ? ([B] extends [A] ? true : false) : false

// ─── The packaged module: its manifest on its own vocabulary, and its route factory ─────────────────────────────
const helpKit = createContributionKit<{ module: "Help"; permission: "help.read" }>()

export const manifest = helpKit.defineModule({
  name: "Help",
  when: {module: "Help", permission: "help.read"},
  contributes: [],
})

export function routes<TParent extends AnyRoute, const TPath extends string = "help">(
  parent: TParent,
  path: TPath = "help" as TPath
) {
  // Marked with the module's name, so moduleMounts finds where the application mounted it (ADR-0201).
  const help = createRoute({getParentRoute: () => parent, path, staticData: {elarion: {module: "Help"}}})
  const topics = createRoute({getParentRoute: () => help, path: "/", component: () => null})
  const topic = createRoute({getParentRoute: () => help, path: "$topic", component: () => null})
  return [help.addChildren([topics, topic])] as const
}

routes satisfies RouteFactory

// ─── The application: one typed line registers the module under its root ────────────────────────────────────────
const rootRoute = createRootRoute()
const indexRoute = createRoute({getParentRoute: () => rootRoute, path: "/"})
const clientsRoute = createRoute({getParentRoute: () => rootRoute, path: "/clients"})

const routeTree = rootRoute.addChildren([indexRoute, clientsRoute, ...routes(rootRoute, "support")])
type Tree = typeof routeTree

export type ApplicationAndModuleRoutesAreTyped = Expect<
  Equal<RouteIds<Tree>, "__root__" | "/" | "/clients" | "/support" | "/support/" | "/support/$topic">
>
export type ModuleParamsAreTyped = Expect<Same<RouteById<Tree, "/support/$topic">["types"]["allParams"], { topic: string }>>
export type ModuleFullPathIsTyped = Expect<Equal<RouteById<Tree, "/support/$topic">["fullPath"], "/support/$topic">>

// Without a path the module hangs at its own default path.
const defaultTree = rootRoute.addChildren([indexRoute, ...routes(rootRoute)])
export type DefaultPathIsTheModules = Expect<
  Equal<RouteIds<typeof defaultTree>, "__root__" | "/" | "/help" | "/help/" | "/help/$topic">
>

// Under a parent with a path of its own, the module's paths follow it.
const adminRoute = createRoute({getParentRoute: () => rootRoute, path: "admin"})
const adminTree = rootRoute.addChildren([adminRoute.addChildren([...routes(adminRoute)])])
export type ParentPathIsKept = Expect<
  Equal<RouteById<typeof adminTree, "/admin/help/$topic">["fullPath"], "/admin/help/$topic">
>

// ─── The discovered module: its manifest joins the application's in one registry ────────────────────────────────
const appKit = createContributionKit<{ module: "Clients" | "Help"; permission: "clients.list" | "help.read" }>()
const clientsManifest = appKit.defineModule({name: "Clients", when: {module: "Clients"}, contributes: []})

const discovered: PackagedUiModule<RouteFactory> = {package: "@acme/help", module: "Help", manifest, routes}
const manifests: ReadonlyArray<ModuleManifest> = [clientsManifest, discovered.manifest, ...uiModules.map((module) => module.manifest)]
export const registry = createContributionRegistry(manifests, createStaticCapabilities({}))

// The zero-edit alternative: every discovered module's routes, typed only as AnyRoute.
export const untypedTree = rootRoute.addChildren([indexRoute, ...uiModules.flatMap((module) => module.routes(rootRoute))])

// ─── Module mounts (ADR-0201): read from the application's own typed router, handed to the registry ─────────────────
const router = createRouter({routeTree})
export const mountedRegistry = createContributionRegistry(manifests, createStaticCapabilities({}), {mounts: moduleMounts(router)})
// The marker is typed on every route; a wrong shape is an error.
// @ts-expect-error the module's name is a string
export const wrongMarker = createRoute({getParentRoute: () => rootRoute, path: "x", staticData: {elarion: {module: 1}}})

// ─── A guarded route factory (spec 0062, FR-007): the factory guard type-checks under a generic parent ──────────
const helpGuards = createRouteFactoryGuards<{ module: "Help"; permission: "help.read" }>()

export function guardedRoutes<TParent extends AnyRoute, const TPath extends string = "guarded-help">(
  parent: TParent,
  path: TPath = "guarded-help" as TPath
) {
  const help = createRoute({
    getParentRoute: () => parent,
    path,
    staticData: {elarion: {module: "Help"}},
    beforeLoad: helpGuards.redirectUnless({module: "Help", permission: "help.read"}, "/"),
  })
  const topics = createRoute({getParentRoute: () => help, path: "/", component: () => null})
  return [help.addChildren([topics])] as const
}

guardedRoutes satisfies RouteFactory

// @ts-expect-error the factory guard checks its clause against the module's vocabulary
helpGuards.redirectUnless({module: "Clients"}, "/")

// Under an application whose router context carries the snapshot, and under one whose context does not.
const contextRoot = createRootRouteWithContext<{ caps: CapabilityReader }>()()
export const guardedTree = contextRoot.addChildren([...guardedRoutes(contextRoot)])
export const guardedPlainTree = rootRoute.addChildren([...guardedRoutes(rootRoute, "plain")])
export type GuardedRoutesAreTyped = Expect<
  Equal<RouteIds<typeof guardedTree>, "__root__" | "/guarded-help" | "/guarded-help/">
>
