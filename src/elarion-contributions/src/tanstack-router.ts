// TanStack Router adapter — deliberately a single semantic helper, not routing machinery (an ADR-0032
// non-goal): routes stay module-owned TanStack subtrees composed with the router's own API. What the
// framework owns is the `when` clause, and a route guard must evaluate it with exactly the slot-filter
// semantics (AND, fail-closed) — this sub-export exists so that never drifts. The guard takes the same
// `when` object a sidebar item declares, so "this page and its nav entry gate identically" is one literal.
// Besides the guard it names the route factory convention of packaged UI modules (ADR-0165) and reads the module
// mounts from a created router (ADR-0201), so a packaged module's navigation follows where the application mounts it.
import {redirect, type AnyRoute} from "@tanstack/react-router"
import {evaluateWhen, type CapabilityReader, type ModuleMounts, type Vocabulary, type WhenClause} from "./index.js"

declare module "@tanstack/react-router" {
  interface StaticDataRouteOption {
    /**
     * Elarion's facts about the route (ADR-0201). A packaged UI module's route factory marks the route it hangs under
     * the application's parent with its module's name, `{ module: "TimeTracking" }`, so {@link moduleMounts} finds
     * where the application mounted it.
     */
    readonly elarion?: { readonly module: string }
  }
}

/**
 * The route factory a packaged UI module exports as `routes` (ADR-0165): it hangs the module's routes under the parent
 * the application chooses, at `path` or the module's own default path, and returns them for the parent's
 * `addChildren`. The application registers it with one line, `rootRoute.addChildren([...timeTracking(rootRoute)])`.
 *
 * Write the factory generic in the parent and the path, as below, so the routes it returns carry the application's
 * types: a factory that takes `AnyRoute` or a plain `string` still runs, but its paths degrade the application's
 * typed links. Inside, the module links relative to its own routes (`to=".."`, `to="./$entryId"`), since it does not
 * know where it hangs; a link into another module goes through the shell contract's navigation, untyped.
 *
 * Mark the module's top route with the module's name (`staticData: {elarion: {module: …}}`): {@link moduleMounts}
 * reads it, so the module's navigation, written relative to its routes (`to: "~/"`), follows the path the application
 * chose (ADR-0201).
 *
 * @example
 * ```ts
 * export function routes<TParent extends AnyRoute, const TPath extends string = "time-tracking">(
 *   parent: TParent,
 *   path: TPath = "time-tracking" as TPath
 * ) {
 *   const module = createRoute({getParentRoute: () => parent, path, staticData: {elarion: {module: "TimeTracking"}}})
 *   const week = createRoute({getParentRoute: () => module, path: "/", component: lazyRouteComponent(…)})
 *   return [module.addChildren([week])] as const
 * }
 * routes satisfies RouteFactory
 * ```
 */
export type RouteFactory = <TParent extends AnyRoute>(parent: TParent, path?: string) => ReadonlyArray<AnyRoute>

/** What {@link moduleMounts} reads of a created router: every route by id, with its full path and its static data. */
export interface RouterRoutes {
  readonly routesById: Readonly<Record<string, {
    readonly fullPath: string
    readonly options: { readonly staticData?: { readonly elarion?: { readonly module: string } } }
  }>>
}

/**
 * The module mounts of a created router (ADR-0201): each module whose route factory marked its top route
 * (`staticData: {elarion: {module: "TimeTracking"}}`) with that route's full path, such as `{ TimeTracking: "/hours" }`.
 * Pass them to the contribution registry, which resolves the module-relative paths of each module's contributions
 * (`to: "~/"`) against them. Throws when two routes carry one module's name: the module is mounted twice, and its
 * navigation could lead to either.
 *
 * @example
 * ```ts
 * const router = createRouter({routeTree: rootRoute.addChildren([...timeTracking(rootRoute, "hours")])})
 * const registry = createContributionRegistry(manifests, caps, {mounts: moduleMounts(router)})
 * ```
 */
export function moduleMounts(router: RouterRoutes): ModuleMounts {
  const mounts = new Map<string, string>()
  for (const route of Object.values(router.routesById)) {
    const module = route.options.staticData?.elarion?.module
    if (module === undefined) continue
    const previous = mounts.get(module)
    if (previous !== undefined) {
      throw new Error(
        `The module "${module}" is mounted twice, at "${previous}" and at "${route.fullPath}". Call its route factory ` +
        `once, or mark only one of the routes with staticData: { elarion: { module: "${module}" } }.`
      )
    }
    mounts.set(module, route.fullPath)
  }
  return Object.fromEntries(mounts)
}

/** The router-context shape the guard reads — the app's router context carries the capability snapshot. */
export interface GuardContext {
  readonly context: { readonly caps: CapabilityReader }
}

/**
 * A `beforeLoad` guard: redirects to `to` unless the `when` clause holds against the capability snapshot
 * in the router context — the route-level mirror of a contribution's `when`, so a deep link into a hidden
 * module bounces instead of rendering. UX only: the handlers behind the route still enforce their own
 * `[RequirePermission]`/`[FeatureGate]` on every call.
 *
 * @example
 * ```ts
 * createRoute({ path: "/invoices", beforeLoad: redirectUnless({ module: "Invoicing" }, "/"), … })
 * ```
 */
export function redirectUnless<V extends Vocabulary = Vocabulary>(
  when: WhenClause<V>,
  to: string
): (opts: GuardContext) => void {
  return ({context}) => {
    if (!evaluateWhen(when, context.caps)) {
      throw redirect({to})
    }
  }
}

/** The vocabulary-bound guard factory — the router-side sibling of `createContributionKit`. */
export interface RouteGuards<V extends Vocabulary> {
  redirectUnless(when: WhenClause<V>, to: string): (opts: GuardContext) => void
}

/**
 * Binds the route guards to an application's capability vocabulary, so a route's `when` clause is
 * compile-checked against the same generated literal unions as a manifest's. Purely a typing layer.
 */
export function createRouteGuards<V extends Vocabulary>(): RouteGuards<V> {
  return {redirectUnless}
}
