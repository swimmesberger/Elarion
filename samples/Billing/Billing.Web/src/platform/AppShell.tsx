// The application shell. The sidebar is not hard-coded: it renders whatever the enabled modules contributed
// to the shell's navigation point (`shellNavigation`, owned by the shell contract of
// @swimmesberger/elarion-ui-headless), so adding a module never edits this file: the review-isolation test of
// ADR-0032, extended to the frontend. How the items look is this app's; what an item carries is the contract's.
import {Link, Outlet} from "@tanstack/react-router"
import type {Contribution} from "@swimmesberger/elarion-contributions"
import {useContributions} from "@swimmesberger/elarion-contributions/react"
import {
  navigationTree, shellNavigation, shellNavigationSections, useLabels, type NavigationItem,
} from "@swimmesberger/elarion-ui-headless/react"
import {ShellSearch} from "@/platform/ShellSearch"

export function AppShell() {
  const {top, groups} = navigationTree(useContributions(shellNavigation), useContributions(shellNavigationSections))
  const labels = useLabels()
  return (
    <div className="flex min-h-screen">
      <aside className="w-56 shrink-0 border-r px-3 py-6">
        <div className="mb-6 px-3">
          <Link to="/">
            <span className="text-lg font-semibold">Billing</span>
          </Link>
          <p className="text-xs text-muted-foreground">Elarion sample</p>
        </div>
        <ShellSearch/>
        <nav className="flex flex-col gap-1">
          {top.map((item) => <NavigationLink key={item.id} item={item}/>)}
          {groups.map(({section, items}) => (
            <div key={section.id} role="group" aria-label={labels.t(section.label)} className="mt-4 flex flex-col gap-1">
              <p className="px-3 text-xs font-medium text-muted-foreground">{labels.t(section.label)}</p>
              {items.map((item) => <NavigationLink key={item.id} item={item}/>)}
            </div>
          ))}
        </nav>
      </aside>
      <main className="min-w-0 flex-1 px-8 py-10">
        <Outlet/>
      </main>
    </div>
  )
}

function NavigationLink({item}: { readonly item: Contribution<NavigationItem> }) {
  const labels = useLabels()
  return (
    <Link
      to={item.to}
      className="flex items-center gap-2 rounded-md px-3 py-2 text-sm text-muted-foreground hover:bg-accent hover:text-foreground"
      activeProps={{className: "bg-accent font-medium text-foreground"}}
    >
      {item.icon !== undefined && <item.icon className="h-4 w-4" aria-hidden/>}
      {labels.t(item.label)}
    </Link>
  )
}
