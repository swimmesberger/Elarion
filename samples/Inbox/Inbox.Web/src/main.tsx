import "./index.css"
import {StrictMode, useMemo, type ReactNode} from "react"
import {createRoot} from "react-dom/client"
import {QueryClient, QueryClientProvider} from "@tanstack/react-query"
import {RouterProvider} from "@tanstack/react-router"
import {createContributionRegistry} from "@swimmesberger/elarion-contributions"
import {ContributionProvider} from "@swimmesberger/elarion-contributions/react"
import {moduleMounts} from "@swimmesberger/elarion-contributions/tanstack-router"
import {useConfirmDialog, useToaster} from "@swimmesberger/elarion-ui"
import {createLabels} from "@swimmesberger/elarion-ui-headless"
import {createShell, ShellProvider} from "@swimmesberger/elarion-ui-headless/react"
import {createRouterNavigation} from "@swimmesberger/elarion-ui-headless/tanstack-router"
import {labels as serviceAccounts} from "@swimmesberger/elarion-app-passwords"
import {labels as auditTrail} from "@swimmesberger/elarion-audit-trail"
import {labels as independentAgents} from "@swimmesberger/elarion-independent-agents"
import {uiModules} from "virtual:elarion-ui-modules"
import {router} from "./app.tsx"
import {createSessionCapabilities, type ClientSnapshot} from "./generated/session-client.ts"
import {rpc} from "./rpc.ts"

// What this person may do, read once: it decides which pages and buttons show. The host checks every call itself.
const capabilities = createSessionCapabilities((await rpc.elarion.session({})) as ClientSnapshot)
const registry = createContributionRegistry(uiModules.map((module) => module.manifest), capabilities, {mounts: moduleMounts(router)})
const labels = createLabels({
  locale: "en-GB",
  messages: {
    ...serviceAccounts, ...independentAgents, ...auditTrail,
    "audit.resource.drafts": "Draft",
    "audit.action.drafts.write": "Wrote a draft",
    "audit.action.drafts.send": "Sent an answer",
  },
})

/** The application's implementation of the shell contract (ADR-0112), which the packages' pages ask for all they need. */
function Shell({children}: { readonly children: ReactNode }) {
  const {confirm, dialog} = useConfirmDialog()
  const {notify, toaster} = useToaster()
  const shell = useMemo(
    () => createShell({
      navigation: createRouterNavigation(router), capabilities, notify, confirm, labels, transport: {rpcUrl: "/rpc"},
    }),
    [notify, confirm],
  )
  return <ShellProvider value={shell}>{children}{dialog}{toaster}</ShellProvider>
}

createRoot(document.getElementById("root")!).render(
  <StrictMode>
    <QueryClientProvider client={new QueryClient()}>
      <ContributionProvider registry={registry}>
        <Shell><RouterProvider router={router} context={{caps: capabilities}}/></Shell>
      </ContributionProvider>
    </QueryClientProvider>
  </StrictMode>,
)
