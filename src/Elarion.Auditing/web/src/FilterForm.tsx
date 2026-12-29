// The filter of the trail. Applying it changes the page's address, and the address is what the list asks for.
import {useEffect, useState, type FormEvent} from "react"
import {
  Button, Checkbox, Field, Input, Select, SelectContent, SelectItem, SelectTrigger, SelectValue,
} from "@swimmesberger/elarion-ui"
import {useLabels} from "@swimmesberger/elarion-ui-headless/react"
import {fromForm, OUTCOMES, PRESETS, timeOf, toForm, type TrailAddress, type TrailForm} from "./address.js"
import type {Outcome} from "./types.js"

const ANY = "any"
type TextPart = "resource" | "id" | "user" | "action" | "trace" | "from" | "before"

export function FilterForm({address, onAddress}: {
  readonly address: TrailAddress
  readonly onAddress: (address: TrailAddress) => void
}) {
  const labels = useLabels()
  const {timeZone} = labels
  const [form, setForm] = useState<TrailForm>(() => toForm(address, timeZone))
  // A related link or the browser's back button changes the address without the form.
  const key = JSON.stringify(address)
  useEffect(() => setForm(toForm(JSON.parse(key) as TrailAddress, timeZone)), [key, timeZone])
  const set = (part: Partial<TrailForm>) => setForm((current) => ({...current, ...part}))
  const needsResource = form.id.trim() !== "" && form.resource.trim() === ""
  const submit = (event: FormEvent) => {
    event.preventDefault()
    if (!needsResource) onAddress(fromForm(form, timeZone))
  }
  const text = (part: TextPart, options: { readonly description?: string; readonly error?: string; readonly type?: string } = {}) => (
    <Field
      label={`auditTrail.filter.${part}`}
      description={options.description === undefined ? undefined : labels.t(options.description)}
      error={options.error}
    >
      {(control) => <Input {...control} type={options.type ?? "text"} value={form[part]} onChange={(event) => set({[part]: event.target.value})}/>}
    </Field>
  )
  return (
    <form role="search" aria-label={labels.t("auditTrail.filter")} onSubmit={submit} className="mb-4 flex flex-col gap-3 rounded-lg border p-3">
      <div role="group" aria-label={labels.t("auditTrail.preset")} className="flex flex-wrap gap-2">
        {PRESETS.map((preset) => (
          <Button
            key={preset} type="button" size="sm" variant="outline"
            // With what the form holds, so a preset does not throw away what was typed.
            onClick={() => onAddress({...withoutTime(fromForm(form, timeZone)), ...timeOf(preset, Date.now(), timeZone)})}
          >
            {labels.t(`auditTrail.preset.${preset}`)}
          </Button>
        ))}
      </div>
      <div className="grid items-start gap-3 sm:grid-cols-2 lg:grid-cols-4">
        {text("resource", {description: "auditTrail.filter.resource.description"})}
        {text("id", {error: needsResource ? "auditTrail.filter.id.needsResource" : undefined})}
        {text("user")}
        {text("action", {description: "auditTrail.filter.action.description"})}
        <Field label="auditTrail.filter.outcome">
          {(control) => (
            <Select value={form.outcome === "" ? ANY : form.outcome} onValueChange={(value) => set({outcome: value === ANY ? "" : value as Outcome})}>
              <SelectTrigger {...control} className="w-full"><SelectValue/></SelectTrigger>
              <SelectContent>
                <SelectItem value={ANY}>{labels.t("auditTrail.filter.outcome.any")}</SelectItem>
                {OUTCOMES.map((outcome) => <SelectItem key={outcome} value={outcome}>{labels.t(`auditTrail.outcome.${outcome}`)}</SelectItem>)}
              </SelectContent>
            </Select>
          )}
        </Field>
        {text("trace", {description: "auditTrail.filter.trace.description"})}
        {text("from", {type: "datetime-local"})}
        {text("before", {type: "datetime-local"})}
      </div>
      <label className="flex items-center gap-2 text-sm">
        <Checkbox checked={form.reads} onCheckedChange={(checked) => set({reads: checked === true})}/>
        {labels.t("auditTrail.filter.reads")}
      </label>
      <div className="flex gap-2">
        <Button type="submit" size="sm">{labels.t("auditTrail.filter.apply")}</Button>
        <Button type="button" size="sm" variant="ghost" onClick={() => {
          setForm(toForm({}, timeZone))
          onAddress({})
        }}>
          {labels.t("auditTrail.filter.clear")}
        </Button>
      </div>
    </form>
  )
}

function withoutTime({from: _from, before: _before, ...rest}: TrailAddress): TrailAddress {
  return rest
}
