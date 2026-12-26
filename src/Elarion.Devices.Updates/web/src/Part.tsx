import type {ReactNode} from "react"
import {useLabels} from "@swimmesberger/elarion-ui-headless/react"

/** A part of the page under its heading. */
export function Part({title, children}: { readonly title: string; readonly children: ReactNode }) {
  const labels = useLabels()
  const text = labels.t(title)
  return (
    <section aria-label={text} className="flex flex-col gap-2">
      <h2 className="text-sm font-medium">{text}</h2>
      {children}
    </section>
  )
}
