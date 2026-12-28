import {StrictMode} from "react"
import {createRoot} from "react-dom/client"
import {QueryClient, QueryClientProvider} from "@tanstack/react-query"
import {RouterProvider} from "@tanstack/react-router"
import {createContributionRegistry, place} from "@swimmesberger/elarion-contributions"
import {ContributionProvider} from "@swimmesberger/elarion-contributions/react"
import {moduleMounts} from "@swimmesberger/elarion-contributions/tanstack-router"
import {shellNavigation} from "@swimmesberger/elarion-ui-headless/react"
import {updates} from "@/lib/updates"
import {loadCapabilities} from "@/platform/session"
import {ShellRoot} from "@/platform/ShellRoot"
import {manifests, router} from "./app"
import "./index.css"

const queryClient = new QueryClient()

// The look follows the system's light or dark preference: the token values in index.css switch under `.dark`.
const prefersDark = window.matchMedia("(prefers-color-scheme: dark)")
const applyColorScheme = () => document.documentElement.classList.toggle("dark", prefersDark.matches)
applyColorScheme()
prefersDark.addEventListener("change", applyColorScheme)

// A new deployment is reloaded into when the user goes to another page.
router.subscribe("onResolved", (event) => updates.navigationResolved({pathChanged: event.pathChanged}))

// One snapshot per boot gates contributions (the registry), routes (the router context) and the bound
// components (the shell) alike. Refreshing after login or a context change means fetching again and rebuilding all three.
// The module mounts, read from the router, resolve a packaged module's navigation ("~/") to where app.tsx mounted it.
// The placements are this application's say over the modules' items (ADR-0216): the packaged TimeTracking module ranks
// its item last; Billing puts it between Clients and Invoices, where time is booked, without editing the module.
const caps = await loadCapabilities()
const registry = createContributionRegistry(manifests, caps, {
  mounts: moduleMounts(router),
  placements: [place(shellNavigation, {"time-tracking.time": {order: 15}})],
})

createRoot(document.getElementById("root")!).render(
  <StrictMode>
    <QueryClientProvider client={queryClient}>
      <ContributionProvider registry={registry}>
        <ShellRoot router={router} caps={caps}>
          <RouterProvider router={router} context={{caps}}/>
        </ShellRoot>
      </ContributionProvider>
    </QueryClientProvider>
  </StrictMode>
)
