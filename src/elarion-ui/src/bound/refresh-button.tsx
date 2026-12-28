// Reads a page again: the way to it in a host without client events, and for a person who does not want to wait for one.
import {RefreshCwIcon} from "lucide-react"
import {useLabels} from "@swimmesberger/elarion-ui-headless/react"
import {cn} from "../lib/cn.js"
import {Button} from "../primitives/button.js"

/** The props of {@link RefreshButton}. */
export interface RefreshButtonProps {
  /** Whether the page is being read now; the button waits for it. */
  readonly fetching: boolean
  readonly onClick: () => void
}

/** The button in a page's header that reads again what the page shows. */
export function RefreshButton({fetching, onClick}: RefreshButtonProps) {
  const labels = useLabels()
  return (
    <Button type="button" variant="outline" size="sm" onClick={onClick} disabled={fetching}>
      <RefreshCwIcon aria-hidden className={cn(fetching && "animate-spin")}/>
      {labels.t("elarion.action.refresh")}
    </Button>
  )
}
