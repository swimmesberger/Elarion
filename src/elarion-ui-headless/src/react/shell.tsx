// The shell contract (ADR-0112, section 4): what every application's shell gives a user interface module, and
// the frontend side of the required ports. The application implements it once with <ShellProvider>; a module and
// Elarion's components call useShell(). It fixes what a module can count on, not how the shell looks.
import {
  Component,
  createContext,
  useContext,
  useMemo,
  type AnchorHTMLAttributes,
  type ComponentType,
  type ErrorInfo,
  type ReactNode,
} from "react"
import {
  defineExtensionPoint,
  resolveModuleLink,
  type CapabilityReader,
  type LinkParams,
} from "@swimmesberger/elarion-contributions"
import {createLabels, type Labels} from "../labels.js"
import {clientEventSource, type ClientEventSource, type ClientEvents} from "../gating.js"

/**
 * Where a link or a navigation leads, besides its path: the module the path is relative to, and the values of its
 * `$name` segments (ADR-0214).
 */
export interface ShellNavigationTarget {
  /**
   * The module whose routes `to` is relative to: `to` is then module-relative (`"~/$clientId"`) and resolves against
   * where the application mounted that module. A module's link component names its own module, so another module's UI
   * package links to its pages without knowing their URLs.
   */
  readonly module?: string
  /** The values of the path's `$name` segments, encoded into the path. */
  readonly params?: LinkParams
}

/** The props of the shell's link component: a target path and what an anchor takes. */
export interface ShellLinkProps extends Omit<AnchorHTMLAttributes<HTMLAnchorElement>, "href">, ShellNavigationTarget {
  /** The path to go to: absolute in the application (`/invoices/42`), or relative to `module`'s routes (`~/42`). */
  readonly to: string
  /** Replace the current history entry instead of pushing one. */
  readonly replace?: boolean
  readonly children?: ReactNode
}

/** Options of {@link ShellNavigation.navigate}. */
export interface ShellNavigateOptions extends ShellNavigationTarget {
  readonly replace?: boolean
}

/**
 * Navigation, so a module never imports the application's router. A target that names a module resolves against the
 * module mounts (ADR-0201); the shell's default navigation knows none, so a module's link needs a navigation over the
 * application's router (`createRouterNavigation(router)` of `/tanstack-router`).
 */
export interface ShellNavigation {
  readonly Link: ComponentType<ShellLinkProps>
  navigate(to: string, options?: ShellNavigateOptions): void
}

/** What the capability reader adds for action gating: the signed-in state, as the generated snapshot has it. */
export interface ShellCapabilities extends CapabilityReader {
  readonly user?: { readonly isAuthenticated: boolean }
}

/** A notification: a short message the shell shows (a toast, a banner). */
export interface ShellNotification {
  readonly kind: "success" | "error" | "info" | "warning"
  readonly title: string
  readonly description?: string
}

/** A question the shell asks before something happens. */
export interface ConfirmRequest {
  readonly title?: string
  readonly description?: string
  readonly confirmLabel?: string
  readonly cancelLabel?: string
  /** The action destroys something; the confirm button looks like it. */
  readonly destructive?: boolean
}

/** Where a module's generated client sends its calls: the host it is composed into. */
export interface ShellTransport {
  /**
   * Where the host maps the operations (`https://api.example.com/rpc`): the generated client's `url`, each operation
   * served at it plus `/` and the operation name.
   */
  readonly rpcUrl: string
  /**
   * What the routes of the host's other HTTP endpoints are appended to, such as a file a module exports
   * (`https://api.example.com`). What stands before the `/rpc` of {@link rpcUrl} when omitted, else its origin.
   */
  readonly httpUrl?: string
  /** Headers for every call: credentials, trace propagation. */
  readonly headers?: () => HeadersInit | Promise<HeadersInit>
  readonly fetch?: typeof fetch
}

/** The props of the shell's error boundary. */
export interface ShellErrorBoundaryProps {
  readonly children?: ReactNode
  /** What to render instead of a child that threw; the shell's default when omitted. */
  readonly fallback?: (error: unknown, reset: () => void) => ReactNode
}

/** The services of the shell contract. */
export interface Shell {
  readonly navigation: ShellNavigation
  /** The capability snapshot: modules, permissions, roles, flags; `canCall` reads it. */
  readonly capabilities: ShellCapabilities
  notify(notification: ShellNotification): void
  /** Asks the person; resolves true when they confirm. */
  confirm(request: ConfirmRequest): Promise<boolean>
  /** Labels and formatting: locale, time zone, numbers, dates. */
  readonly labels: Labels
  readonly transport: ShellTransport
  /**
   * Client events, when the host has them: lists query again on the topics they name, and a module's page follows
   * its own (the Jobs page, `jobs.changed`). The application's one events client, which also reads the host's stream.
   */
  readonly events?: ClientEventSource
  readonly ErrorBoundary: ComponentType<ShellErrorBoundaryProps>
}

/**
 * What a shell must supply; every other service has a default. `events` takes the client events as the application
 * has them: what the generated `createElarionEvents(...)` returns, or its `createElarionEventsClient(...)`.
 */
export type ShellInit = Pick<Shell, "capabilities" | "transport">
  & Partial<Omit<Shell, "capabilities" | "transport" | "events">>
  & { readonly events?: ClientEvents }

/**
 * A shell from what the application supplies, with defaults for the rest: plain anchors and `location` for
 * navigation, `console` for notifications, `window.confirm` for confirmation, Elarion's English labels, and an
 * error boundary that shows the error's message.
 */
export function createShell(init: ShellInit): Shell {
  return {
    navigation: init.navigation ?? defaultNavigation,
    capabilities: init.capabilities,
    notify: init.notify ?? defaultNotify,
    confirm: init.confirm ?? defaultConfirm,
    labels: init.labels ?? createLabels(),
    transport: init.transport,
    events: init.events === undefined ? undefined : clientEventSource(init.events),
    ErrorBoundary: init.ErrorBoundary ?? ShellErrorBoundary,
  }
}

const ShellContext = createContext<Shell | null>(null)
const fallbackLabels = createLabels()

/** Gives the tree its shell. `value` is a whole {@link Shell} or what {@link createShell} completes. */
export function ShellProvider({value, children}: { readonly value: Shell | ShellInit; readonly children?: ReactNode }) {
  const shell = useMemo(() => (isShell(value) ? value : createShell(value)), [value])
  return <ShellContext.Provider value={shell}>{children}</ShellContext.Provider>
}

function isShell(value: Shell | ShellInit): value is Shell {
  return (
    value.navigation !== undefined &&
    value.labels !== undefined &&
    typeof value.notify === "function" &&
    typeof value.confirm === "function" &&
    value.ErrorBoundary !== undefined &&
    (value.events === undefined || !("$client" in value.events))
  )
}

/** The shell; throws outside a <ShellProvider>. */
export function useShell(): Shell {
  const shell = useContext(ShellContext)
  if (shell === null) {
    throw new Error("useShell requires a <ShellProvider> above it: the application's shell implements the shell contract once.")
  }
  return shell
}

/** The shell, or undefined outside a <ShellProvider>: for a primitive that also works without one. */
export function useOptionalShell(): Shell | undefined {
  return useContext(ShellContext) ?? undefined
}

/** The shell's labels, or Elarion's English defaults outside a shell; `t` is the function most components need. */
export function useLabels(): Labels {
  return useContext(ShellContext)?.labels ?? fallbackLabels
}

/** A link through the shell's navigation. */
export function ShellLink(props: ShellLinkProps) {
  const {Link} = useShell().navigation
  return <Link {...props}/>
}

// Plain anchors and location, which know no module mounts: a target that names a module throws and says why.
const defaultNavigation: ShellNavigation = {
  Link: ({to, replace: _replace, module, params, children, ...rest}) => (
    <a href={resolveModuleLink(to, {module, params}, {})} {...rest}>{children}</a>
  ),
  navigate(to, options) {
    const path = resolveModuleLink(to, {module: options?.module, params: options?.params}, {})
    if (options?.replace === true) {
      globalThis.location?.replace(path)
    } else {
      globalThis.location?.assign(path)
    }
  },
}

function defaultNotify(notification: ShellNotification): void {
  const write = notification.kind === "error" ? console.error : console.info
  write(`[${notification.kind}] ${notification.title}${notification.description ? ` — ${notification.description}` : ""}`)
}

function defaultConfirm(request: ConfirmRequest): Promise<boolean> {
  const text = [request.title, request.description].filter(Boolean).join("\n\n")
  return Promise.resolve(typeof globalThis.confirm === "function" ? globalThis.confirm(text) : false)
}

interface BoundaryState {
  readonly error: unknown
  readonly failed: boolean
}

/** The default error boundary: renders `fallback`, or the error's message with a retry button. */
export class ShellErrorBoundary extends Component<ShellErrorBoundaryProps, BoundaryState> {
  static override contextType = ShellContext
  declare context: Shell | null
  override state: BoundaryState = {error: undefined, failed: false}

  static getDerivedStateFromError(error: unknown): BoundaryState {
    return {error, failed: true}
  }

  override componentDidCatch(error: unknown, info: ErrorInfo): void {
    console.error("A part of the page failed to render.", error, info.componentStack)
  }

  private readonly reset = () => this.setState({error: undefined, failed: false})

  override render(): ReactNode {
    if (!this.state.failed) return this.props.children
    if (this.props.fallback !== undefined) return this.props.fallback(this.state.error, this.reset)
    const labels = this.context?.labels ?? fallbackLabels
    return (
      <div role="alert">
        <p>{labels.t("elarion.error.internal.title")}</p>
        <button type="button" onClick={this.reset}>{labels.t("elarion.action.retry")}</button>
      </div>
    )
  }
}

// The shell's extension points. Their payloads are Elarion's, so one contribution fits every application's shell;
// texts are label keys the shell resolves through its labels, icons are components that take a className (any icon
// of the icon set Elarion's components use).

/** An icon component, as lucide-react's are. */
export type ShellIcon = ComponentType<{ readonly className?: string; readonly "aria-hidden"?: boolean | "true" | "false" }>

/** A section of the navigation that items name. */
export interface NavigationSection {
  /** Label key of the section's heading. */
  readonly label: string
}

/** An entry of the navigation. The contribution's `order` orders it within its section. */
export interface NavigationItem {
  /** Label key. */
  readonly label: string
  readonly icon?: ShellIcon
  /**
   * The path it goes to: absolute in the application, or relative to the contributing module's routes (`"~/"`,
   * `"~/entries"`), which the registry resolves against where the application mounted them (ADR-0201).
   */
  readonly to: string
  /** The id of the section it belongs to; none puts it at the top. */
  readonly section?: string
  /** Its rank among a phone's tabs, lower first; an unranked item is reachable only under "more". */
  readonly phoneTab?: number
}

/** A section of the settings page. */
export interface SettingsSection {
  readonly label: string
  readonly description?: string
  readonly icon?: ShellIcon
  readonly component: ComponentType
}

/** A widget on the dashboard. */
export interface DashboardWidget {
  readonly label: string
  readonly component: ComponentType
  /** How much room it asks for; the shell decides the layout. */
  readonly size?: "small" | "medium" | "large"
}

/**
 * One hit of a search provider. A provider that names its module writes `to` relative to that module's routes, as its
 * links do: `{to: "~/$id", module: Modules.Jobs, params: {id}}`.
 */
export interface SearchResult extends ShellNavigationTarget {
  readonly id: string
  /** The text shown, already resolved (it is data, not a label key). */
  readonly title: string
  readonly description?: string
  readonly to: string
  readonly icon?: ShellIcon
}

/** What a search provider gets beside the text. */
export interface SearchContext {
  /** Aborted when the person typed on or left. */
  readonly signal: AbortSignal
  /** Where the module's generated client sends its calls: `createJobsClient(context.transport)`. */
  readonly transport: ShellTransport
  /** The shell's labels, for a provider that finds a record by its name in the person's language. */
  readonly labels: Labels
  /** Whether the person holds a permission, for a provider that asks several operations. */
  can(permission: string): boolean
}

/**
 * A provider of the shell's search: the shell asks every provider and groups their hits under `label`. Asked for a text
 * that cannot be anything it knows, a provider answers nothing and does not call the server.
 */
export interface SearchProvider {
  readonly label: string
  search(text: string, context: SearchContext): Promise<readonly SearchResult[]>
}

/** A quick action: a command palette entry or a "new …" button. Either `to` or `run`. */
export interface QuickAction {
  readonly label: string
  readonly icon?: ShellIcon
  /** The path it goes to, absolute or relative to the contributing module's routes (`"~/"`), as a navigation item's. */
  readonly to?: string
  readonly run?: () => void | Promise<void>
  /** A keyboard shortcut the shell may bind (`mod+k`). */
  readonly shortcut?: string
}

/**
 * The section every operator module's navigation item names (ADR-0317). The application contributes it where it wants
 * it and under the name it wants: `contribute(shellNavigationSections, [{...operationsSection, order: 100}])`. Without
 * it the items show at the top.
 */
export const operationsSection = {
  id: "elarion.operations",
  label: "elarion.nav.operations",
} as const satisfies NavigationSection & { readonly id: string }

/** The navigation's sections. */
export const shellNavigationSections = defineExtensionPoint<NavigationSection>("elarion.shell.navigation-sections")
/** The navigation's items. Their `to` is a path the registry resolves when a module writes it relative to its routes. */
export const shellNavigation = defineExtensionPoint<NavigationItem>("elarion.shell.navigation", {paths: ["to"]})
/** The settings page's sections. */
export const shellSettingsSections = defineExtensionPoint<SettingsSection>("elarion.shell.settings-sections")
/** The dashboard's widgets. */
export const shellDashboardWidgets = defineExtensionPoint<DashboardWidget>("elarion.shell.dashboard-widgets")
/** The search's providers. */
export const shellSearchProviders = defineExtensionPoint<SearchProvider>("elarion.shell.search-providers")
/** The quick actions. Their `to` is a path, as a navigation item's. */
export const shellQuickActions = defineExtensionPoint<QuickAction>("elarion.shell.quick-actions", {paths: ["to"]})

/** A section of the navigation with its items. */
export interface NavigationGroup<TItem, TSection> {
  readonly section: TSection
  readonly items: readonly TItem[]
}

/**
 * The navigation as a tree: the items at the top, and each section that has one with its items. An item whose section
 * nobody contributed is at the top, so it is never lost.
 *
 * @example
 * ```tsx
 * const {top, groups} = navigationTree(useContributions(shellNavigation), useContributions(shellNavigationSections))
 * ```
 */
export function navigationTree<
  TItem extends { readonly section?: string },
  TSection extends { readonly id: string },
>(
  items: readonly TItem[],
  sections: readonly TSection[]
): { readonly top: readonly TItem[]; readonly groups: readonly NavigationGroup<TItem, TSection>[] } {
  return {
    top: items.filter((item) => item.section === undefined || !sections.some((section) => section.id === item.section)),
    groups: sections
      .map((section) => ({section, items: items.filter((item) => item.section === section.id)}))
      .filter((group) => group.items.length > 0),
  }
}

/**
 * The navigation items a phone shows as tabs: the ranked ones, lowest rank first, at most `max`. The rest stay
 * reachable under "more", so a person whose top-ranked items are hidden still gets a full tab bar.
 */
export function phoneTabs<T extends NavigationItem>(items: readonly T[], max = 4): T[] {
  return items
    .filter((item) => item.phoneTab !== undefined)
    .sort((a, b) => (a.phoneTab ?? 0) - (b.phoneTab ?? 0))
    .slice(0, max)
}
