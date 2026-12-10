// The shell's navigation over TanStack Router: a link component and `navigate`, so the application hands its
// router to the shell once and a module never imports it.
import {Link} from "@tanstack/react-router"
import type {ShellLinkProps, ShellNavigation} from "./react/shell.js"

/**
 * What this function needs of a TanStack router: its `navigate`. Typed loosely on purpose: the application's
 * router is typed by its own copy of the router package, which a linked or differently versioned copy of this
 * package's types would not accept as `AnyRouter`.
 */
export interface NavigatingRouter {
  readonly navigate: (options: never) => unknown
}

/**
 * The shell contract's navigation for a TanStack router. Targets are plain paths: links between modules are
 * untyped by design, since a module cannot know the application's route tree.
 */
export function createRouterNavigation(router: NavigatingRouter): ShellNavigation {
  const navigate = router.navigate as (options: { readonly to: string; readonly replace?: boolean }) => unknown
  function RouterLink({to, replace, children, ...rest}: ShellLinkProps) {
    // The route tree is the application's; a path from a module is checked by the router at run time.
    return <Link {...(rest as object)} to={to as never} replace={replace}>{children}</Link>
  }
  return {
    Link: RouterLink,
    navigate(to, options) {
      void navigate({to, replace: options?.replace})
    },
  }
}
