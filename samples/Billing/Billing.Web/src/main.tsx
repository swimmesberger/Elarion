import {StrictMode} from "react"
import {createRoot} from "react-dom/client"
import {QueryClient, QueryClientProvider} from "@tanstack/react-query"
import {RouterProvider} from "@tanstack/react-router"
import {Toaster} from "sonner"
import {createContributionRegistry} from "@swimmesberger/elarion-contributions"
import {ContributionProvider} from "@swimmesberger/elarion-contributions/react"
import {moduleMounts} from "@swimmesberger/elarion-contributions/tanstack-router"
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

// One snapshot per boot gates contributions (the registry), routes (the router context) and the bound
// components (the shell) alike. Refreshing after login or a context change means fetching again and rebuilding all three.
// The module mounts, read from the router, resolve a packaged module's navigation ("~/") to where app.tsx mounted it.
const caps = await loadCapabilities()
const registry = createContributionRegistry(manifests, caps, {mounts: moduleMounts(router)})

createRoot(document.getElementById("root")!).render(
  <StrictMode>
    <QueryClientProvider client={queryClient}>
      <ContributionProvider registry={registry}>
        <ShellRoot router={router} caps={caps}>
          <RouterProvider router={router} context={{caps}}/>
        </ShellRoot>
        <Toaster position="bottom-right" richColors theme="system"/>
      </ContributionProvider>
    </QueryClientProvider>
  </StrictMode>
)
