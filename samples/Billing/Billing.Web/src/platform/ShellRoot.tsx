// The app's implementation of the shell contract (ADR-0112): the one place that says how this app navigates,
// notifies, confirms, labels and reaches its API. Module pages ask the shell through `useShell()` and the bound
// components; none of them imports the router, the toaster or the RPC URL to do so.
import {useMemo, type ReactNode} from "react"
import type {AnyRouter} from "@tanstack/react-router"
import {createShell, ShellProvider} from "@swimmesberger/elarion-ui-headless/react"
import {createRouterNavigation} from "@swimmesberger/elarion-ui-headless/tanstack-router"
import {useConfirmDialog, useToaster} from "@swimmesberger/elarion-ui"
import type {SessionCapabilities} from "@/generated/session-client"
import {events, rpcUrl} from "@/lib/rpc"
import {updates} from "@/lib/updates"
import {labels} from "@/platform/labels"

export function ShellRoot({router, caps, children}: {
  readonly router: AnyRouter
  readonly caps: SessionCapabilities
  readonly children: ReactNode
}) {
  // The UI package's dialog and its notifications; both functions keep their identity, so the shell is built once.
  const {confirm, dialog} = useConfirmDialog()
  const {notify, toaster} = useToaster()
  const shell = useMemo(
    () =>
      createShell({
        navigation: createRouterNavigation(router),
        capabilities: caps,
        notify,
        confirm,
        labels,
        transport: {rpcUrl, onServerBuild: updates.serverBuild},
        events,
      }),
    [router, caps, notify, confirm]
  )
  return (
    <ShellProvider value={shell}>
      {children}
      {dialog}
      {toaster}
    </ShellProvider>
  )
}
