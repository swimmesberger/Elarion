// A progress bar on Radix (spec 0114).
import type {ComponentProps} from "react"
import {Progress as ProgressPrimitive} from "radix-ui"
import {useLabels} from "@swimmesberger/elarion-ui-headless/react"
import {cn} from "../lib/cn.js"

/** The props of {@link Progress}: a bar needs a name, of its own or that of a text on the page. */
export type ProgressProps = Omit<ComponentProps<typeof ProgressPrimitive.Root>, "value" | "aria-label" | "aria-labelledby" | "children"> & {
  /** How much is done, of `max` (100 when omitted); `null` while nobody knows. */
  readonly value: number | null
} & (
  | { readonly "aria-label": string; readonly "aria-labelledby"?: never }
  | { readonly "aria-labelledby": string; readonly "aria-label"?: never }
)

/** How far something is. */
export function Progress({value, max = 100, className, ...props}: ProgressProps) {
  const labels = useLabels()
  const shown = value === null ? null : Math.max(0, Math.min(max, value))
  return (
    <ProgressPrimitive.Root
      data-slot="progress"
      value={shown}
      max={max}
      getValueLabel={(current, whole) => labels.formatNumber(current / whole, {style: "percent"})}
      className={cn("h-2 w-full overflow-hidden rounded-full bg-muted", className)}
      {...props}
    >
      <ProgressPrimitive.Indicator
        className={cn("h-full rounded-full bg-primary transition-[width] motion-reduce:transition-none", shown === null && "w-1/3 animate-pulse")}
        style={shown === null ? undefined : {width: `${(shown / max) * 100}%`}}
      />
    </ProgressPrimitive.Root>
  )
}
