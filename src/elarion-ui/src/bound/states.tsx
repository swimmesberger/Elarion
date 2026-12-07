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

function isErrorView(value: unknown): value is ErrorView {
  return typeof value === "object" && value !== null && "kind" in value && "fieldErrors" in value && "retryable" in value
}

/** What a failed load or command shows, by the error's kind; `onRetry` adds a retry button where a retry can help. */
export function ErrorState({error, onRetry, className}: {
  readonly error: unknown
  readonly onRetry?: () => void
  readonly className?: string
}) {
  const labels = useLabels()
  const view = isErrorView(error) ? error : classifyError(error)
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
        <p className="font-mono text-xs text-muted-foreground">{labels.t("elarion.error.internal.reference", {reference: view.reference})}</p>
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

/** A page's title, its description and its actions. */
export function PageHeader({title, description, actions, className, ...props}: Omit<ComponentProps<"header">, "title"> & {
  readonly title: ReactNode
  readonly description?: ReactNode
  readonly actions?: ReactNode
}) {
  return (
    <header data-slot="page-header" className={cn("mb-4 flex flex-wrap items-start justify-between gap-3", className)} {...props}>
      <div className="flex flex-col gap-1">
        <h1 className="text-lg font-semibold">{title}</h1>
        {description !== undefined && <p className="text-sm text-muted-foreground">{description}</p>}
      </div>
      {actions !== undefined && <div className="flex items-center gap-2">{actions}</div>}
    </header>
  )
}
