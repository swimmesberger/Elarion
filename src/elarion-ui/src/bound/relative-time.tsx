// A time as people say it, in the shell's locale and time zone (spec 0114).
import type {ComponentProps} from "react"
import {useLabels, useNow} from "@swimmesberger/elarion-ui-headless/react"
import {cn} from "../lib/cn.js"

/** The props of {@link RelativeTime}, and a `time`'s. */
export interface RelativeTimeProps extends Omit<ComponentProps<"time">, "children" | "dateTime"> {
  /** A timestamp, as the server writes it. */
  readonly value: string | number | Date
  /** Whether the exact time stands beside it. Leave it out only where the page shows the exact time elsewhere. */
  readonly exact?: boolean
}

/** "5 minutes ago" with the exact time beside it; it stays right while the page is open. */
export function RelativeTime({value, exact = true, className, ...props}: RelativeTimeProps) {
  const labels = useLabels()
  const now = useNow()
  const exactText = labels.formatDateTime(value)
  return (
    <time
      data-slot="relative-time"
      dateTime={new Date(value).toISOString()}
      title={exact ? undefined : exactText}
      className={cn("inline-flex flex-wrap items-baseline gap-x-2", className)}
      {...props}
    >
      {/* A page rendered on the server was rendered a moment ago. */}
      <span suppressHydrationWarning>{labels.formatRelativeTime(value, now)}</span>
      {exact && <> <span className="text-xs text-muted-foreground">{exactText}</span></>}
    </time>
  )
}
