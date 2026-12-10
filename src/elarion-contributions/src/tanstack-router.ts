// TanStack Router adapter — deliberately a single semantic helper, not routing machinery (an ADR-0032
// non-goal): routes stay module-owned TanStack subtrees composed with the router's own API. What the
// framework owns is the `when` clause, and a route guard must evaluate it with exactly the slot-filter
// semantics (AND, fail-closed) — this sub-export exists so that never drifts. The guard takes the same
// `when` object a sidebar item declares, so "this page and its nav entry gate identically" is one literal.
// Besides the guard it names the route factory convention of packaged UI modules (ADR-0165), a type only.
import {redirect, type AnyRoute} from "@tanstack/react-router"
import {evaluateWhen, type CapabilityReader, type Vocabulary, type WhenClause} from "./index.js"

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
 * @example
 * ```ts
 * export function routes<TParent extends AnyRoute, const TPath extends string = "time-tracking">(
 *   parent: TParent,
 *   path: TPath = "time-tracking" as TPath
 * ) {
 *   const module = createRoute({getParentRoute: () => parent, path})
 *   const week = createRoute({getParentRoute: () => module, path: "/", component: lazyRouteComponent(…)})
 *   return [module.addChildren([week])] as const
 * }
 * routes satisfies RouteFactory
 * ```
 */
export type RouteFactory = <TParent extends AnyRoute>(parent: TParent, path?: string) => ReadonlyArray<AnyRoute>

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
