// The shell's navigation over TanStack Router: a link component and `navigate`, so the application hands its
// router to the shell once and a module never imports it.
import {Link} from "@tanstack/react-router"
import {resolveModuleLink, type ModuleMounts} from "@swimmesberger/elarion-contributions"
import {moduleMounts, type RouterRoutes} from "@swimmesberger/elarion-contributions/tanstack-router"
import type {ShellLinkProps, ShellNavigation} from "./react/shell.js"

/**
 * What this function needs of a TanStack router: its `navigate`, and its routes, from which a link that names a module
 * finds where the application mounted it. Typed loosely on purpose: the application's router is typed by its own copy
 * of the router package, which a linked or differently versioned copy of this package's types would not accept as
 * `AnyRouter`.
 */
export interface NavigatingRouter {
  readonly navigate: (options: never) => unknown
  readonly routesById?: unknown
}

interface RouterTarget {
  readonly to: string
  readonly search?: Readonly<Record<string, string>>
}

// A path with a query as the router takes it. Each value stays the text it is: parsed from the address, an id of digits
// would be a number, and a long one another number.
function target(path: string): RouterTarget {
  const query = path.indexOf("?")
  if (query < 0) return {to: path}
  return {to: path.slice(0, query), search: Object.fromEntries(new URLSearchParams(path.slice(query + 1)))}
}

/**
 * The shell contract's navigation for a TanStack router. Targets are plain paths: links between modules are untyped by
 * design, since a module cannot know the application's route tree. A target that names a module (`module: "Clients",
 * to: "~/$clientId"`) resolves against the module mounts of the router (ADR-0201, ADR-0214), read when a link first
 * needs them and again when the router's routes change.
 */
export function createRouterNavigation(router: NavigatingRouter): ShellNavigation {
  const navigate = router.navigate as (options: RouterTarget & { readonly replace?: boolean }) => unknown
  let mountsOf: unknown
  let mounts: ModuleMounts = {}
  function currentMounts(): ModuleMounts {
    if (router.routesById !== mountsOf) {
      mountsOf = router.routesById
      mounts = mountsOf === undefined ? {} : moduleMounts(router as RouterRoutes)
    }
    return mounts
  }
  function resolve(to: string, module: string | undefined, params: ShellLinkProps["params"]): string {
    return module === undefined && params === undefined ? to : resolveModuleLink(to, {module, params}, currentMounts())
  }

  function RouterLink({to, replace, module, params, children, ...rest}: ShellLinkProps) {
    // The route tree is the application's; a path from a module is checked by the router at run time.
    const {to: path, ...query} = target(resolve(to, module, params))
    return <Link {...(rest as object)} to={path as never} {...(query as object)} replace={replace}>{children}</Link>
  }
  return {
    Link: RouterLink,
    navigate(to, options) {
      void navigate({...target(resolve(to, options?.module, options?.params)), replace: options?.replace})
    },
  }
}
