// The export of a time as a file, with the page's filter. The file comes over the shell's transport, so it works for every way
// an application signs its calls, and a refusal is an error in the dialog instead of a page with JSON.
import {useState, type FormEvent} from "react"
import {
  Button, Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle, ErrorState, Field, Input,
} from "@swimmesberger/elarion-ui"
import {instantToWallTime, wallTimeToInstant} from "@swimmesberger/elarion-ui-headless"
import {useLabels} from "@swimmesberger/elarion-ui-headless/react"
import {toFilter, type TrailAddress} from "./address.js"
import {useAuditTrailHttpClient} from "./generated/module-client.js"
import {refusalText} from "./names.js"
import {saveFile} from "./save-file.js"

const DAY = 86_400_000

export function ExportDialog({address, open, onOpenChange}: {
  readonly address: TrailAddress
  readonly open: boolean
  readonly onOpenChange: (open: boolean) => void
}) {
  const labels = useLabels()
  return (
    <Dialog open={open} onOpenChange={onOpenChange}>
      <DialogContent>
        <DialogHeader>
          <DialogTitle>{labels.t("auditTrail.export.title")}</DialogTitle>
          <DialogDescription>{labels.t("auditTrail.export.description")}</DialogDescription>
        </DialogHeader>
        <Form address={address} onClose={() => onOpenChange(false)}/>
      </DialogContent>
    </Dialog>
  )
}

// Mounted while the dialog is open, so the times are those of the filter each time, and what failed is gone.
function Form({address, onClose}: { readonly address: TrailAddress; readonly onClose: () => void }) {
  const http = useAuditTrailHttpClient()
  const labels = useLabels()
  const {timeZone} = labels
  const [from, setFrom] = useState(() => instantToWallTime(address.from ?? Date.now() - 30 * DAY, timeZone))
  const [before, setBefore] = useState(() => instantToWallTime(address.before ?? Date.now(), timeZone))
  const [state, setState] = useState<{ readonly isRunning: boolean; readonly error?: unknown }>({isRunning: false})
  // The export leaves nothing out, so whether the list shows the reads says nothing about the file.
  const {from: _from, before: _before, includeReads: _reads, ...filter} = toFilter(address) ?? {}
  const submit = async (event: FormEvent) => {
    event.preventDefault()
    const times = {from: wallTimeToInstant(from, timeZone), before: wallTimeToInstant(before, timeZone)}
    if (times.from === undefined || times.before === undefined) return
    setState({isRunning: true})
    try {
      saveFile(await http.call("auditTrail.export", {...filter, ...times}), "audit-trail.csv")
      onClose()
    } catch (error) {
      setState({isRunning: false, error})
    }
  }
  const time = (label: string, value: string, change: (value: string) => void) => (
    <Field label={label} required error={value === "" ? "auditTrail.export.needsTime" : undefined}>
      {(control) => <Input {...control} type="datetime-local" value={value} onChange={(event) => change(event.target.value)}/>}
    </Field>
  )
  const parts = Object.values(filter).map(String)
  return (
    <form onSubmit={(event) => void submit(event)} className="flex flex-col gap-4">
      {time("auditTrail.filter.from", from, setFrom)}
      {time("auditTrail.filter.before", before, setBefore)}
      {parts.length > 0 && <p className="text-sm text-muted-foreground">{labels.t("auditTrail.export.filter", {filter: parts.join(", ")})}</p>}
      {state.isRunning && <p role="status" className="text-sm text-muted-foreground">{labels.t("auditTrail.export.running")}</p>}
      <ErrorState compact error={state.error} message={refusalText(state.error)}/>
      <DialogFooter>
        <Button type="button" variant="outline" onClick={onClose}>{labels.t("elarion.action.cancel")}</Button>
        <Button type="submit" disabled={state.isRunning}>{labels.t("auditTrail.export")}</Button>
      </DialogFooter>
    </form>
  )
}
