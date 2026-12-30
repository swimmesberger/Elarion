// What all agents did and do, with the filter in the page's address (spec 0167, FR-053 and FR-057).
import {useEffect, useState, type FormEvent} from "react"
import {
  Button, Field, Input, PageHeader, RefreshButton, Select, SelectContent, SelectItem, SelectTrigger, SelectValue,
} from "@swimmesberger/elarion-ui"
import {useIsFetching, useQueryClient} from "@tanstack/react-query"
import {useCanCall, useLabels} from "@swimmesberger/elarion-ui-headless/react"
import {EFFECTS, fromForm, STATES, toFilter, toForm, type TasksAddress, type TasksForm} from "./address.js"
import {useIndependentAgentsClient} from "./generated/module-client.js"
import {BackToAgents} from "./parts.js"
import {useAgents} from "./queries.js"
import {TasksTable} from "./TasksTable.js"

const ANY = "any"
const LIST = {queryKey: ["independentAgents.tasks.list"]} as const

export function TasksPage({address, onAddress}: {
  readonly address: TasksAddress
  /** Moves to the page with another filter in its address. */
  readonly onAddress: (address: TasksAddress) => void
}) {
  const labels = useLabels()
  const queryClient = useQueryClient()
  const isFetching = useIsFetching(LIST) > 0
  const mayListAgents = useCanCall(useIndependentAgentsClient(), "independentAgents.list").allowed
  const asked = JSON.stringify(address)
  return (
    <section>
      <PageHeader
        back={mayListAgents && <BackToAgents/>}
        title={labels.t("independentAgents.tasks")} description={labels.t("independentAgents.tasks.what")}
        actions={<RefreshButton fetching={isFetching} onClick={() => void queryClient.invalidateQueries(LIST)}/>}
      />
      <Filters address={address} onAddress={onAddress}/>
      {/* Another filter is another list, which starts at its first page. */}
      <TasksTable key={asked} filter={toFilter(address)} empty={asked === "{}" ? "independentAgents.tasks.none" : "independentAgents.tasks.noMatch"}/>
    </section>
  )
}

function Filters({address, onAddress}: { readonly address: TasksAddress; readonly onAddress: (address: TasksAddress) => void }) {
  const labels = useLabels()
  const {timeZone} = labels
  const {data} = useAgents()
  const [form, setForm] = useState<TasksForm>(() => toForm(address, timeZone))
  // A link or the browser's back button changes the address without the form.
  const key = JSON.stringify(address)
  useEffect(() => setForm(toForm(JSON.parse(key) as TasksAddress, timeZone)), [key, timeZone])
  const set = (part: keyof TasksForm, value: string) => setForm((current) => ({...current, [part]: value}))
  const submit = (event: FormEvent) => {
    event.preventDefault()
    onAddress(fromForm(form, timeZone))
  }
  const text = (part: "key" | "from" | "before", type = "text") => (
    <Field label={`independentAgents.filter.${part}`}>
      {(control) => <Input {...control} type={type} value={form[part]} onChange={(event) => set(part, event.target.value)}/>}
    </Field>
  )
  const choice = (part: "agent" | "state" | "effect", options: readonly { readonly value: string; readonly text: string }[]) => (
    <Field label={`independentAgents.filter.${part}`}>
      {(control) => (
        <Select value={form[part] === "" ? ANY : form[part]} onValueChange={(value) => set(part, value === ANY ? "" : value)}>
          <SelectTrigger {...control} className="w-full"><SelectValue/></SelectTrigger>
          <SelectContent>
            <SelectItem value={ANY}>{labels.t("independentAgents.filter.any")}</SelectItem>
            {options.map((option) => <SelectItem key={option.value} value={option.value}>{option.text}</SelectItem>)}
          </SelectContent>
        </Select>
      )}
    </Field>
  )
  const agents = (data?.agents ?? []).map(({serviceAccountId, name}) => ({value: serviceAccountId, text: name}))
  // The address can name an agent whose account is gone.
  if (form.agent !== "" && !agents.some(({value}) => value === form.agent)) agents.push({value: form.agent, text: form.agent})
  return (
    <form role="search" aria-label={labels.t("independentAgents.filter")} onSubmit={submit} className="mb-4 flex flex-col gap-3 rounded-lg border p-3">
      <div className="grid items-start gap-3 sm:grid-cols-2 lg:grid-cols-3">
        {choice("agent", agents)}
        {choice("state", STATES.map((value) => ({value, text: labels.t(`independentAgents.taskState.${value}`)})))}
        {choice("effect", EFFECTS.map((value) => ({value, text: labels.t(`independentAgents.effect.${value}`)})))}
        {text("key")}
        {text("from", "datetime-local")}
        {text("before", "datetime-local")}
      </div>
      <div className="flex gap-2">
        <Button type="submit" size="sm">{labels.t("independentAgents.filter.apply")}</Button>
        <Button type="button" size="sm" variant="ghost" onClick={() => {
          setForm(toForm({}, timeZone))
          onAddress({})
        }}>
          {labels.t("independentAgents.filter.clear")}
        </Button>
      </div>
    </form>
  )
}
