// The app's implementation of the shell contract (ADR-0112): the one place that says how this app navigates,
// notifies, confirms, labels and reaches its API. Module pages ask the shell through `useShell()` and the bound
// components; none of them imports the router, sonner or the RPC URL to do so.
import {useMemo, type ReactNode} from "react"
import {toast} from "sonner"
import type {AnyRouter} from "@tanstack/react-router"
import {createShell, ShellProvider} from "@swimmesberger/elarion-ui-headless/react"
import {createRouterNavigation} from "@swimmesberger/elarion-ui-headless/tanstack-router"
import {useConfirmDialog} from "@swimmesberger/elarion-ui"
import type {SessionCapabilities} from "@/generated/session-client"
import {events, eventsUrl, rpcUrl} from "@/lib/rpc"
import {labels} from "@/platform/labels"

export function ShellRoot({router, caps, children}: {
  readonly router: AnyRouter
  readonly caps: SessionCapabilities
  readonly children: ReactNode
}) {
  // The confirmation is the UI package's dialog; the notifications are this app's toaster.
  const {confirm, dialog} = useConfirmDialog()
  const shell = useMemo(
    () =>
      createShell({
        navigation: createRouterNavigation(router),
        capabilities: caps,
        notify: ({kind, title, description}) => toast[kind](title, {description}),
        confirm,
        labels,
        transport: {rpcUrl, eventsUrl},
        events,
      }),
    [router, caps, confirm]
  )
  return (
    <ShellProvider value={shell}>
      {children}
      {dialog}
    </ShellProvider>
  )
}
