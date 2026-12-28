// The filter of the runs. Applying it changes the page's address, and the address is what the list asks for.
import {useEffect, useState, type FormEvent} from "react"
import {Button, Field, Input, Select, SelectContent, SelectItem, SelectTrigger, SelectValue} from "@swimmesberger/elarion-ui"
import {useLabels} from "@swimmesberger/elarion-ui-headless/react"
import {CHOICES, fromForm, toForm, type RunsAddress, type RunsForm, type StateChoice} from "./address.js"
import type {WorkflowList} from "./types.js"
import {workflowTitle} from "./words.js"

const ANY = "any"

export function FilterForm({address, list, onAddress}: {
  readonly address: RunsAddress
  /** The workflows to choose from; without them the name is typed. */
  readonly list: WorkflowList | undefined
  readonly onAddress: (address: RunsAddress) => void
}) {
  const labels = useLabels()
  const {timeZone} = labels
  const [form, setForm] = useState<RunsForm>(() => toForm(address, timeZone))
  // A link or the browser's back button changes the address without the form.
  const key = JSON.stringify(address)
  useEffect(() => setForm(toForm(JSON.parse(key) as RunsAddress, timeZone)), [key, timeZone])
  const set = (part: Partial<RunsForm>) => setForm((current) => ({...current, ...part}))
  const submit = (event: FormEvent) => {
    event.preventDefault()
    onAddress(fromForm(form, timeZone))
  }
  const text = (part: Exclude<keyof RunsForm, "state">, type = "text") => (
    <Field label={`workflows.filter.${part}`}>
      {(control) => <Input {...control} type={type} value={form[part]} onChange={(event) => set({[part]: event.target.value})}/>}
    </Field>
  )
  const choice = (part: "workflow" | "state", options: readonly { readonly value: string; readonly text: string }[]) => (
    <Field label={`workflows.filter.${part}`}>
      {(control) => (
        <Select value={form[part] === "" ? ANY : form[part]} onValueChange={(value) => set({[part]: value === ANY ? "" : value})}>
          <SelectTrigger {...control} className="w-full"><SelectValue/></SelectTrigger>
          <SelectContent>
            <SelectItem value={ANY}>{labels.t(`workflows.filter.${part}.any`)}</SelectItem>
            {options.map((option) => <SelectItem key={option.value} value={option.value}>{option.text}</SelectItem>)}
          </SelectContent>
        </Select>
      )}
    </Field>
  )
  // The address can name one that is not in the list, such as a former name.
  const names = [...new Set([...(list?.workflows.map(({name}) => name) ?? []), form.workflow].filter((name) => name !== ""))]
  const states: readonly StateChoice[] = CHOICES
  return (
    <form role="search" aria-label={labels.t("workflows.filter")} onSubmit={submit} className="mb-4 flex flex-col gap-3 rounded-lg border p-3">
      <div className="grid items-start gap-3 sm:grid-cols-2 lg:grid-cols-4">
        {list === undefined ? text("workflow") : choice("workflow", names.map((name) => ({value: name, text: workflowTitle(labels, name)})))}
        {choice("state", states.map((state) => ({value: state, text: labels.t(`workflows.state.${state}`)})))}
        {text("key")}
        {text("trace")}
        {text("from", "datetime-local")}
        {text("before", "datetime-local")}
        {text("endedFrom", "datetime-local")}
        {text("endedBefore", "datetime-local")}
      </div>
      <div className="flex gap-2">
        <Button type="submit" size="sm">{labels.t("workflows.filter.apply")}</Button>
        <Button type="button" size="sm" variant="ghost" onClick={() => {
          setForm(toForm({}, timeZone))
          onAddress({})
        }}>
          {labels.t("workflows.filter.clear")}
        </Button>
      </div>
    </form>
  )
}
