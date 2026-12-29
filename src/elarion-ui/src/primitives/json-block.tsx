// A JSON value as it is stored, for a person who has to read it: a job's command, a step's answer.
import type {ComponentProps} from "react"
import {cn} from "../lib/cn.js"

/** The props of {@link JsonBlock}, and a `pre`'s; name it with `aria-label` where no heading does. */
export interface JsonBlockProps extends Omit<ComponentProps<"pre">, "children"> {
  readonly value: unknown
}

/** A JSON value, indented; a long one scrolls. */
export function JsonBlock({value, className, ...props}: JsonBlockProps) {
  return (
    <pre data-slot="json-block" className={cn("max-h-96 max-w-full overflow-auto rounded-md border bg-muted/40 p-3 font-mono text-xs", className)} {...props}>
      {JSON.stringify(value, null, 2)}
    </pre>
  )
}
