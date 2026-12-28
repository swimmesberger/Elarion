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
  RefreshCwIcon,
  ServerCrashIcon,
  WifiOffIcon,
  type LucideIcon,
} from "lucide-react"
import {classifyError, errorLabelKeys, type ErrorKind, type ErrorView, type Labels} from "@swimmesberger/elarion-ui-headless"
import {useLabels, type ShellIcon} from "@swimmesberger/elarion-ui-headless/react"
import {cn} from "../lib/cn.js"
import {Alert} from "../primitives/alert.js"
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
  rate_limited: ClockIcon,
  internal: ServerCrashIcon,
  unavailable: ClockIcon,
  timeout: ClockIcon,
  network: WifiOffIcon,
  contract_mismatch: RefreshCwIcon,
  cancelled: BanIcon,
}

// The kinds whose server message is written for the person (a rule, a validation, a conflict): it is shown as
// the description. The others get Elarion's text, since their message is technical.
const SERVER_WORDED: ReadonlySet<ErrorKind> = new Set(["business_rule", "validation", "conflict", "decision_required"])

/** The props of {@link ErrorState}. */
export interface ErrorStateProps {
  /** What a call threw, or its {@link ErrorView}; nothing shows without one. */
  readonly error: unknown
  /** Adds a retry button where a retry can help. Where page and server do not fit together, a reload button shows without it. */
  readonly onRetry?: () => void
  /** What to say instead of the text for the error's kind: a label key, or the text itself. */
  readonly message?: string
  /** A line or two beside other content (above a table, in a dialog) instead of a block in the content's place. */
  readonly compact?: boolean
  readonly className?: string
}

/** What a failed load or command shows, by the error's kind. */
export function ErrorState({error, onRetry, message, compact = false, className}: ErrorStateProps) {
  const labels = useLabels()
  if (error === undefined || error === null) return null
  const view = classifyError(error)
  const {title, description} = wording(labels, view, message)
  const reference = view.reference !== undefined && (
    <p className="flex max-w-full items-center gap-1 text-xs text-muted-foreground">
      <span className="font-mono wrap-anywhere">{labels.t("elarion.error.internal.reference", {reference: view.reference})}</span>
      <CopyButton text={view.reference} what="elarion.error.internal.reference.what"/>
    </p>
  )
  const mayRetry = onRetry !== undefined && view.retryable
  const actions = (mayRetry || view.kind === "contract_mismatch") && (
    <div className="flex flex-wrap items-center gap-2">
      {mayRetry && <Button type="button" variant="outline" size="sm" onClick={onRetry}>{labels.t("elarion.action.retry")}</Button>}
      {view.kind === "contract_mismatch" && (
        <Button type="button" variant="outline" size="sm" onClick={() => globalThis.location.reload()}>
          {labels.t("elarion.action.reload")}
        </Button>
      )}
    </div>
  )
  if (compact) {
    return (
      <Alert role="alert" variant="destructive" data-kind={view.kind} title={title} action={actions} className={className}>
        {description !== undefined && <p>{description}</p>}
        {reference}
      </Alert>
    )
  }
  const Icon = ICONS[view.kind]
  return (
    <div role="alert" data-kind={view.kind} className={cn("flex flex-col items-center gap-3 rounded-lg border border-dashed p-8 text-center", className)}>
      <Icon className="size-8 text-muted-foreground" aria-hidden/>
      <p className="font-medium">{title}</p>
      {description !== undefined && <p className="max-w-prose text-sm text-muted-foreground">{description}</p>}
      {reference}
      {actions}
    </div>
  )
}

function wording(labels: Labels, view: ErrorView, message: string | undefined): { readonly title: string; readonly description: string | undefined } {
  if (message !== undefined) return {title: labels.t(message), description: undefined}
  const keys = errorLabelKeys(view)
  const description = SERVER_WORDED.has(view.kind) && view.message !== ""
    ? view.message
    : labels.has(keys.description) ? labels.t(keys.description) : undefined
  return {title: labels.t(keys.title), description}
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
