// A message in the page. The form's errors and the compact error state are alerts too (spec 0114).
import type {ComponentProps, ReactNode} from "react"
import {cva, type VariantProps} from "class-variance-authority"
import {CircleAlertIcon, CircleCheckIcon, InfoIcon, TriangleAlertIcon, XIcon, type LucideIcon} from "lucide-react"
import {useLabels} from "@swimmesberger/elarion-ui-headless/react"
import {cn} from "../lib/cn.js"
import {Button} from "./button.js"

const alertVariants = cva(
  "flex w-full items-start gap-3 rounded-lg border px-3 py-2.5 text-sm text-foreground [&>svg]:mt-0.5 [&>svg]:size-4 [&>svg]:shrink-0",
  {
    variants: {
      variant: {
        default: "bg-muted/50 [&>svg]:text-muted-foreground",
        success: "border-success/30 bg-success/10 [&>svg]:text-success",
        warning: "border-warning/30 bg-warning/10 [&>svg]:text-warning",
        destructive: "border-destructive/40 bg-destructive/10 [&>svg]:text-destructive",
      },
    },
    defaultVariants: {variant: "default"},
  }
)

type AlertVariant = NonNullable<VariantProps<typeof alertVariants>["variant"]>

const ICONS: Readonly<Record<AlertVariant, LucideIcon>> = {
  default: InfoIcon,
  success: CircleCheckIcon,
  warning: TriangleAlertIcon,
  destructive: CircleAlertIcon,
}

/** The props of {@link Alert}, and a `div`'s. */
export interface AlertProps extends Omit<ComponentProps<"div">, "title"> {
  readonly variant?: AlertVariant
  readonly title?: ReactNode
  /** The rendered icon; the variant's when omitted, none with `null`. */
  readonly icon?: ReactNode
  /** What to do about it, at the end: a button or a link. */
  readonly action?: ReactNode
  /** Shows a close button. The page decides whether the alert comes back. */
  readonly onDismiss?: () => void
}

/**
 * A message in the page. It is read in its place; one that appears because of what the person did takes `role="alert"`
 * (heard at once) or `role="status"` (heard when there is a pause).
 */
export function Alert({variant = "default", title, icon, action, onDismiss, className, children, ...props}: AlertProps) {
  const labels = useLabels()
  const Icon = ICONS[variant]
  return (
    <div data-slot="alert" data-variant={variant} className={cn(alertVariants({variant}), className)} {...props}>
      {icon === undefined ? <Icon aria-hidden/> : icon}
      <div className="flex min-w-0 flex-1 flex-wrap items-start gap-x-4 gap-y-2">
        <div className="flex min-w-0 flex-1 basis-48 flex-col gap-0.5 wrap-anywhere">
          {title !== undefined && <p className="font-medium">{title}</p>}
          {children}
        </div>
        {action}
      </div>
      {onDismiss !== undefined && (
        <Button type="button" variant="ghost" size="icon-sm" className="-my-1 -mr-1.5" onClick={onDismiss}>
          <XIcon aria-hidden/>
          <span className="sr-only">{labels.t("elarion.action.dismiss")}</span>
        </Button>
      )}
    </div>
  )
}
