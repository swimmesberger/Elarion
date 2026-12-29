// The devices: the filter of `devices.list`, the matching devices a page at a time, and a new device. Styling is design
// tokens and Elarion's components only.
import {useState, type FormEvent} from "react"
import {Plus} from "lucide-react"
import {Button, EmptyState, Field, Input, PageHeader, QueryState, RefreshButton, Table, TableBody, TableCell, TableHead, TableHeader, TableRow, TextField} from "@swimmesberger/elarion-ui"
import {ShellLink, useCanCall, useLabels, useShell} from "@swimmesberger/elarion-ui-headless/react"
import {useDevicesClient} from "./generated/module-client.js"
import type {Device, DeviceFilter} from "./types.js"
import {READ_EVERY_MS, useFollowDevices} from "./follow.js"
import {FormDialog} from "./FormDialog.js"
import {Modules} from "./generated/vocabulary.js"
import {KindField} from "./KindField.js"
import {useDeclaredKinds, useKindName} from "./kinds.js"
import {More, usePagedList} from "./pages.js"
import {devicesErrorText, DeviceTime, PresenceBadge, StateBadge} from "./parts.js"

type Filter = Pick<DeviceFilter, "search" | "kind" | "state" | "presence" | "softwareVersion">

const PAGE = 20
const STATES = ["Pending", "Active", "Blocked", "Retired"] as const
const PRESENCES = ["Online", "Offline", "Unknown"] as const

export function DevicesPage() {
  const client = useDevicesClient()
  const labels = useLabels()
  const {navigation} = useShell()
  const [filter, setFilter] = useState<Filter>({})
  const [creating, setCreating] = useState(false)
  const mayCreate = useCanCall(client, "devices.create").allowed
  const mayGet = useCanCall(client, "devices.get").allowed
  const list = usePagedList("devices.list", {...filter}, (after: string | undefined, signal) =>
    client.call("devices.list", {...filter, after, limit: PAGE}, {signal}), {keepPrevious: true, refetchInterval: READ_EVERY_MS})
  useFollowDevices()
  return (
    <section>
      <PageHeader
        title={labels.t("devices.page.title")}
        description={labels.t("devices.page.description")}
        actions={
          <>
            <RefreshButton fetching={list.isFetching} onClick={() => void list.query.refetch()}/>
            {mayCreate && (
              <Button size="sm" onClick={() => setCreating(true)}>
                <Plus aria-hidden/>
                {labels.t("devices.create.open")}
              </Button>
            )}
          </>
        }
      />
      <FilterForm onApply={setFilter}/>
      <QueryState query={list.query} message={devicesErrorText}>
        {(devices) => devices.length === 0
          ? <EmptyState title={labels.t(Object.keys(filter).length === 0 ? "devices.list.empty" : "devices.list.noMatch")}/>
          : <DevicesTable devices={devices} linked={mayGet}/>}
      </QueryState>
      <More list={list} label="devices.list.more"/>
      <FormDialog
        method="devices.create"
        title="devices.create.title"
        description="devices.create.description"
        submitLabel="devices.create.submit"
        initialValues={{}}
        open={creating}
        onOpenChange={setCreating}
        onDone={(device) => {
          if (mayGet) navigation.navigate("~/$deviceId", {module: Modules.Devices, params: {deviceId: device.id}})
        }}
      >
        <KindField name="kind"/>
        <TextField name="name" label="devices.name" autoComplete="off"/>
      </FormDialog>
    </section>
  )
}

function DevicesTable({devices, linked}: { readonly devices: readonly Device[]; readonly linked: boolean }) {
  const labels = useLabels()
  const kindName = useKindName()
  return (
    <Table aria-label={labels.t("devices.page.title")}>
      <TableHeader>
        <TableRow>
          {(["name", "kind", "state", "softwareVersion", "lastSeenAt"] as const).map((column) => (
            <TableHead key={column}>{labels.t(`devices.${column}`)}</TableHead>
          ))}
        </TableRow>
      </TableHeader>
      <TableBody>
        {devices.map((device) => (
          <TableRow key={device.id}>
            <TableCell className="max-w-xs font-medium wrap-anywhere">
              {linked
                ? <ShellLink module={Modules.Devices} to="~/$deviceId" params={{deviceId: device.id}} className="underline-offset-4 hover:underline">{device.name}</ShellLink>
                : device.name}
            </TableCell>
            <TableCell>{kindName(device.kind)}</TableCell>
            <TableCell>
              <span className="flex flex-wrap gap-1">
                <StateBadge state={device.state}/>
                <PresenceBadge presence={device.presence}/>
              </span>
            </TableCell>
            <TableCell className="font-mono text-xs">{device.softwareVersion ?? labels.t("devices.none")}</TableCell>
            <TableCell><DeviceTime value={device.lastSeenAt}/></TableCell>
          </TableRow>
        ))}
      </TableBody>
    </Table>
  )
}

type FilterText = Readonly<Record<keyof Filter, string>>
const EMPTY: FilterText = {search: "", kind: "", state: "", presence: "", softwareVersion: ""}

function FilterForm({onApply}: { readonly onApply: (filter: Filter) => void }) {
  const labels = useLabels()
  const kinds = useDeclaredKinds()
  const kindName = useKindName()
  const [form, setForm] = useState(EMPTY)
  const set = (part: keyof Filter) => (event: { target: { value: string } }) => setForm((current) => ({...current, [part]: event.target.value}))
  const submit = (event: FormEvent) => {
    event.preventDefault()
    onApply(Object.fromEntries(Object.entries(form).map(([part, value]) => [part, value.trim()]).filter(([, value]) => value !== "")))
  }
  const text = (part: "search" | "kind" | "softwareVersion", label: string) => (
    <Field label={label}>{(control) => <Input {...control} value={form[part]} onChange={set(part)}/>}</Field>
  )
  const choice = (part: "kind" | "state" | "presence", label: string, options: readonly (readonly [string, string])[]) => (
    <Field label={label}>
      {(control) => (
        <select
          {...control}
          value={form[part]}
          onChange={set(part)}
          className="h-9 w-full rounded-md border border-input bg-transparent px-3 text-sm shadow-xs outline-none focus-visible:border-ring focus-visible:ring-[3px] focus-visible:ring-ring/50"
        >
          <option value="">{labels.t("devices.filter.any")}</option>
          {options.map(([value, name]) => <option key={value} value={value}>{name}</option>)}
        </select>
      )}
    </Field>
  )
  return (
    <form role="search" aria-label={labels.t("devices.filter.label")} onSubmit={submit} className="mb-4 flex flex-col gap-3 rounded-lg border p-3">
      <div className="grid gap-3 sm:grid-cols-2 lg:grid-cols-5">
        {text("search", "devices.filter.search")}
        {kinds.length === 0
          ? text("kind", "devices.kind")
          : choice("kind", "devices.kind", kinds.map((kind) => [kind.name, kindName(kind.name)]))}
        {choice("state", "devices.state", STATES.map((state) => [state, labels.t(`devices.state.${state}`)]))}
        {choice("presence", "devices.presence", PRESENCES.map((presence) => [presence, labels.t(`devices.presence.${presence}`)]))}
        {text("softwareVersion", "devices.softwareVersion")}
      </div>
      <div className="flex gap-2">
        <Button type="submit" size="sm">{labels.t("devices.filter.apply")}</Button>
        <Button type="button" size="sm" variant="ghost" onClick={() => {
          setForm(EMPTY)
          onApply({})
        }}>
          {labels.t("devices.filter.clear")}
        </Button>
      </div>
    </form>
  )
}
