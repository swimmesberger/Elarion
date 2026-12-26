// The actions on a data table's selection (spec 0115): a bar above the table that is there before the first selection, so
// that ticking a row moves nothing.
import {useState} from "react"
import {XIcon} from "lucide-react"
import type {CallDecision} from "@swimmesberger/elarion-contributions"
import type {ErrorView} from "@swimmesberger/elarion-ui-headless"
import {useShell, type ConfirmRequest, type ListHandle, type ShellIcon} from "@swimmesberger/elarion-ui-headless/react"
import {Button} from "../primitives/button.js"
import {GatedButton} from "./gated-button.js"
import {failureOf, failureOfRejection, type Failure} from "./outcome.js"
import {ErrorState} from "./states.js"

/** An action on the selected rows. Gated by `method`'s requirements when it names one, as a row action is. */
export interface BulkAction<Row> {
  readonly id: string
  /** A label key, or the text itself. */
  readonly label: string
  readonly icon?: ShellIcon
  /** The method the action calls; its requirements gate the action. */
  readonly method?: string
  /** Why these rows refuse the action: a label key or a text, undefined when they do not. */
  readonly refusal?: (rows: readonly Row[]) => string | undefined
  /** Ask before the action runs. */
  readonly confirm?: ConfirmRequest | ((rows: readonly Row[]) => ConfirmRequest)
  readonly destructive?: boolean
  /**
   * Runs the action. A promise blocks the bar until it settles, and the selection is cleared when it succeeded: return a
   * command's `submit` or a mutation's `mutateAsync`.
   */
  readonly onSelect: (rows: readonly Row[]) => unknown
}

export function BulkActions<Row>({list, actions, rows, decide}: {
  readonly list: ListHandle<Row>
  readonly actions: readonly BulkAction<Row>[]
  /** The selected rows of the page. */
  readonly rows: readonly Row[]
  readonly decide: (action: BulkAction<Row>) => CallDecision
}) {
  const shell = useShell()
  const {labels} = shell
  const [running, setRunning] = useState(false)
  const [error, setError] = useState<ErrorView | undefined>(undefined)

  async function run(action: BulkAction<Row>) {
    if (running) return
    setError(undefined)
    setRunning(true)
    let failure: Failure | undefined
    try {
      const request = typeof action.confirm === "function" ? action.confirm(rows) : action.confirm
      if (request !== undefined && !(await shell.confirm(request))) return
      failure = failureOf(await action.onSelect(rows))
    } catch (reason) {
      // A failed command has notified through the shell; nobody has told of a rejection yet.
      failure = failureOfRejection(reason)
      setError(failure.error)
    } finally {
      setRunning(false)
    }
    if (failure === undefined) list.setAllSelected(false)
  }

  const count = rows.length
  return (
    <div role="group" aria-label={labels.t("elarion.list.selection")} aria-busy={running} data-slot="bulk-actions" className="flex flex-col gap-2">
      <div className="flex min-h-12 flex-wrap items-center gap-2 rounded-lg border bg-muted/50 px-3 py-1.5 text-sm">
        <p role="status" className={count === 0 ? "text-muted-foreground" : "mr-2 font-medium"}>
          {labels.t(count === 0 ? "elarion.list.select-hint" : "elarion.list.selected", {count: labels.formatNumber(count)})}
        </p>
        {count > 0 && actions.map((action) => {
          const Icon = action.icon
          return (
            <GatedButton
              key={action.id}
              size="sm"
              variant="outline"
              className={action.destructive ? "text-destructive" : undefined}
              gate={decide(action)}
              refusal={action.refusal?.(rows)}
              disabled={running}
              onClick={() => void run(action)}
            >
              {Icon !== undefined && <Icon aria-hidden/>}
              {labels.t(action.label)}
            </GatedButton>
          )
        })}
        {count > 0 && (
          <Button size="icon-sm" variant="ghost" className="ml-auto" disabled={running} onClick={() => list.setAllSelected(false)}>
            <XIcon aria-hidden/>
            <span className="sr-only">{labels.t("elarion.list.clear-selection")}</span>
          </Button>
        )}
      </div>
      <ErrorState compact error={error}/>
    </div>
  )
}
