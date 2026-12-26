// Labelled facts about one thing: a description list (spec 0114).
import type {ComponentProps, ReactNode} from "react"
import {useLabels} from "@swimmesberger/elarion-ui-headless/react"
import {cn} from "../lib/cn.js"

/** A list of {@link Fact}s: labels in one column, values in the next; on a phone each value below its label. */
export function Facts({className, ...props}: ComponentProps<"dl">) {
  return (
    <dl
      data-slot="facts"
      className={cn("grid grid-cols-1 gap-x-6 gap-y-3 text-sm sm:grid-cols-[fit-content(40%)_minmax(0,1fr)]", className)}
      {...props}
    />
  )
}

/** The props of {@link Fact}, and a `div`'s. */
export interface FactProps extends ComponentProps<"div"> {
  /** A label key, or the text itself. */
  readonly label: string
  /** What to do about it, at the end of the row: a button or a link. */
  readonly action?: ReactNode
}

/** One labelled value in {@link Facts}. */
export function Fact({label, action, className, children, ...props}: FactProps) {
  const labels = useLabels()
  return (
    <div data-slot="fact" className={cn("grid min-w-0 gap-y-0.5 sm:col-span-2 sm:grid-cols-subgrid", className)} {...props}>
      <dt className="text-muted-foreground wrap-anywhere">{labels.t(label)}</dt>
      {/* A bar alone is lower than a line of text: it stands in the middle of the label's line. */}
      <dd className="flex min-w-0 flex-wrap items-start justify-between gap-x-4 gap-y-2 has-[>div>[data-slot=progress]:only-child]:items-center">
        <div className="min-w-0 flex-1 wrap-anywhere">{children}</div>
        {/* A button is higher than the line it belongs to, and must not push the next fact away. */}
        {action !== undefined && <div className="-my-1.5">{action}</div>}
      </dd>
    </div>
  )
}
