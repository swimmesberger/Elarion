// The states every page shares: an error per AppError kind, an empty list, a page's header.
import type {ComponentProps, ReactNode} from "react"
import {
  TriangleAlertIcon,
  BanIcon,
  ClockIcon,
  FileQuestionMarkIcon,
  GitMergeIcon,
  LockIcon,
  LogInIcon,
  ServerCrashIcon,
  WifiOffIcon,
  type LucideIcon,
} from "lucide-react"
import {classifyError, type ErrorKind, type ErrorView} from "@swimmesberger/elarion-ui-headless"
import {useLabels, type ShellIcon} from "@swimmesberger/elarion-ui-headless/react"
import {cn} from "../lib/cn.js"
import {Button} from "../primitives/button.js"
import {CopyButton} from "../primitives/copy-button.js"

const ICONS: Readonly<Record<ErrorKind, LucideIcon>> = {
  validation: TriangleAlertIcon,
  not_found: FileQuestionMarkIcon,
  conflict: GitMergeIcon,
  forbidden: LockIcon,
  unauthorized: LogInIcon,
  business_rule: BanIcon,
  decision_required: TriangleAlertIcon,
  internal: ServerCrashIcon,
  unavailable: ClockIcon,
  timeout: ClockIcon,
  network: WifiOffIcon,
  cancelled: BanIcon,
}

// The kinds whose server message is written for the person (a rule, a validation, a conflict): it is shown as
// the description. The others get Elarion's text, since their message is technical.
const SERVER_WORDED: ReadonlySet<ErrorKind> = new Set(["business_rule", "validation", "conflict", "decision_required"])

export function isErrorView(value: unknown): value is ErrorView {
  return typeof value === "object" && value !== null && "kind" in value && "fieldErrors" in value && "retryable" in value
}

/** The view of whatever a call threw, or of an error that is one already. */
export function errorViewOf(error: unknown): ErrorView {
  return isErrorView(error) ? error : classifyError(error)
}

/** What a failed load or command shows, by the error's kind; `onRetry` adds a retry button where a retry can help. */
export function ErrorState({error, onRetry, className}: {
  readonly error: unknown
  readonly onRetry?: () => void
  readonly className?: string
}) {
  const labels = useLabels()
  const view = errorViewOf(error)
  const Icon = ICONS[view.kind]
  const descriptionKey = `elarion.error.${view.kind}.description`
  const description = SERVER_WORDED.has(view.kind) && view.message !== ""
    ? view.message
    : labels.has(descriptionKey) ? labels.t(descriptionKey) : undefined
  return (
    <div role="alert" data-kind={view.kind} className={cn("flex flex-col items-center gap-3 rounded-lg border border-dashed p-8 text-center", className)}>
      <Icon className="size-8 text-muted-foreground" aria-hidden/>
      <p className="font-medium">{labels.t(`elarion.error.${view.kind}.title`)}</p>
      {description !== undefined && <p className="max-w-prose text-sm text-muted-foreground">{description}</p>}
      {view.reference !== undefined && (
        <p className="flex max-w-full items-center gap-1 text-xs text-muted-foreground">
          <span className="font-mono wrap-anywhere">{labels.t("elarion.error.internal.reference", {reference: view.reference})}</span>
          <CopyButton text={view.reference} what="elarion.error.internal.reference.what"/>
        </p>
      )}
      {onRetry !== undefined && view.retryable && (
        <Button variant="outline" size="sm" onClick={onRetry}>{labels.t("elarion.action.retry")}</Button>
      )}
    </div>
  )
}

/** A list or a place without content. */
export function EmptyState({title, description, icon: Icon, action, className}: {
  readonly title?: ReactNode
  readonly description?: ReactNode
  readonly icon?: ShellIcon
  readonly action?: ReactNode
  readonly className?: string
}) {
  const labels = useLabels()
  return (
    <div data-slot="empty-state" className={cn("flex flex-col items-center gap-2 rounded-lg border border-dashed p-8 text-center", className)}>
      {Icon !== undefined && <Icon className="size-8 text-muted-foreground" aria-hidden/>}
      <p className="text-sm font-medium">{title ?? labels.t("elarion.list.empty")}</p>
      {description !== undefined && <p className="text-sm text-muted-foreground">{description}</p>}
      {action}
    </div>
  )
}

/** The props of {@link PageHeader}: its places, and a header's. */
export interface PageHeaderProps extends Omit<ComponentProps<"header">, "children" | "title"> {
  readonly title: ReactNode
  /** Above the title: a link back, or where the page is. */
  readonly back?: ReactNode
  /** Before the title: the rendered icon of what the page is about. The title names it, so hide it with `aria-hidden`. */
  readonly icon?: ReactNode
  /** Beside the title: the state of what the page is about, a badge or a button that belongs to the title. */
  readonly status?: ReactNode
  readonly description?: ReactNode
  /** Below the title and the description: a line of facts, spaced and wrapped one by one. */
  readonly meta?: ReactNode
  readonly actions?: ReactNode
}

/** A page's header: the way back, the title with its icon and its state, the description, facts and actions. */
export function PageHeader({title, back, icon, status, description, meta, actions, className, ...props}: PageHeaderProps) {
  return (
    <header data-slot="page-header" className={cn("mb-4", className)} {...props}>
      {isShown(back) && <div className="mb-2 text-sm text-muted-foreground">{back}</div>}
      <div className="flex flex-wrap items-start justify-between gap-3">
        <div className="flex min-w-0 flex-col gap-1">
          <div className="flex flex-wrap items-center gap-x-3 gap-y-1">
            <div className="flex min-w-0 items-center gap-2">
              {icon}
              <h1 className="min-w-0 text-lg font-semibold wrap-anywhere">{title}</h1>
            </div>
            {status}
          </div>
          {isShown(description) && <p className="text-sm text-muted-foreground">{description}</p>}
          {isShown(meta) && <div className="flex flex-wrap items-center gap-x-3 gap-y-1 text-sm text-muted-foreground">{meta}</div>}
        </div>
        {/* Never wider than the page: on a phone the actions wrap instead of making it scroll sideways. */}
        {isShown(actions) && <div className="flex max-w-full flex-wrap items-center gap-2">{actions}</div>}
      </div>
    </header>
  )
}

// What React renders as nothing (`condition && <Badge/>`) gets no empty place either.
function isShown(node: ReactNode): boolean {
  return node !== undefined && node !== null && node !== false && node !== ""
}
