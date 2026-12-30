// The application's own pages and those that come with the packages: the service accounts, the agents and the audit trail are
// mounted with one line each, and find the shell through its contract.
import {createRootRouteWithContext, createRoute, createRouter, Link, Outlet} from "@tanstack/react-router"
import {routes as serviceAccounts} from "@swimmesberger/elarion-app-passwords"
import {routes as auditTrail} from "@swimmesberger/elarion-audit-trail"
import {routes as independentAgents} from "@swimmesberger/elarion-independent-agents"
import {useContributions} from "@swimmesberger/elarion-contributions/react"
import {shellNavigation, useLabels} from "@swimmesberger/elarion-ui-headless/react"
import type {SessionCapabilities} from "./generated/session-client.ts"
import {MailPage} from "./MailPage.tsx"
import {MailsPage} from "./MailsPage.tsx"

// The packages' routes read from the context what this person may open, so an address answers as the navigation does.
const root = createRootRouteWithContext<{ readonly caps: SessionCapabilities }>()({component: Shell})

const mails = createRoute({getParentRoute: () => root, path: "/", component: MailsPage})

export const mail = createRoute({getParentRoute: () => root, path: "/mails/$id", component: () => <MailPage id={mail.useParams().id}/>})

export const router = createRouter({
  routeTree: root.addChildren([mails, mail, ...serviceAccounts(root), ...independentAgents(root), ...auditTrail(root)]),
  // Supplied by <RouterProvider context=…> once the session is read.
  context: {caps: undefined!},
})

declare module "@tanstack/react-router" {
  interface Register {
    router: typeof router
  }
}

const item = "rounded-md px-3 py-2 text-sm text-muted-foreground hover:bg-accent hover:text-foreground"
const active = {className: "bg-accent font-medium text-foreground"}

function Shell() {
  const labels = useLabels()
  // What the packages contribute to the navigation, less what this person may not open.
  const operator = useContributions(shellNavigation)
  return (
    <div className="flex min-h-screen">
      <nav className="flex w-52 shrink-0 flex-col gap-1 border-r px-3 py-6">
        <Link to="/" className={item} activeProps={active} activeOptions={{exact: true}}>Mails</Link>
        {operator.map((entry) => (
          <Link key={entry.id} to={entry.to} className={item} activeProps={active}>{labels.t(entry.label)}</Link>
        ))}
      </nav>
      <main className="min-w-0 flex-1 px-8 py-8"><Outlet/></main>
    </div>
  )
}
