// The service accounts of the application by name (spec 0168, FR-005 and FR-013). There are tens of them, so the page reads all
// and filters what it has.
import {useState} from "react"
import {useQuery} from "@tanstack/react-query"
import {Bot} from "lucide-react"
import {
  Badge, Button, EmptyState, Field, Input, PageHeader, QueryState, RefreshButton, RelativeTime, Table, TableBody, TableCell,
  TableHead, TableHeader, TableRow, buttonVariants,
} from "@swimmesberger/elarion-ui"
import {ShellLink, useCanCall, useLabels} from "@swimmesberger/elarion-ui-headless/react"
import {useAppPasswordsClient} from "./generated/module-client.js"
import {Modules} from "./generated/vocabulary.js"
import {messageOf} from "./refusals.js"
import type {Account} from "./types.js"

interface Filter {
  readonly name: string
  readonly state: "" | "enabled" | "disabled"
  readonly appPasswords: "" | "allowed" | "refused"
}

const ALL: Filter = {name: "", state: "", appPasswords: ""}

function matches({name, disabledAt, allowsAppPasswords}: Account, filter: Filter): boolean {
  const isDisabled = (disabledAt ?? null) !== null
  return name.toLocaleLowerCase().includes(filter.name.trim().toLocaleLowerCase())
    && (filter.state === "" || (filter.state === "disabled") === isDisabled)
    && (filter.appPasswords === "" || (filter.appPasswords === "allowed") === allowsAppPasswords)
}

export function AccountsPage() {
  const client = useAppPasswordsClient()
  const labels = useLabels()
  const [filter, setFilter] = useState(ALL)
  const mayCreate = useCanCall(client, "serviceAccounts.create").allowed
  const query = useQuery({
    queryKey: ["serviceAccounts.list", {}],
    queryFn: ({signal}) => client.call("serviceAccounts.list", {}, {signal}),
  })
  return (
    <section>
      <PageHeader
        title={labels.t("serviceAccounts.title")} description={labels.t("serviceAccounts.intro")}
        actions={
          <>
            <RefreshButton fetching={query.isFetching} onClick={() => void query.refetch()}/>
            {mayCreate && query.isSuccess && (
              <ShellLink module={Modules.AppPasswords} to="~/new" className={buttonVariants({size: "sm"})}>{labels.t("serviceAccounts.create")}</ShellLink>
            )}
          </>
        }
      />
      <QueryState query={query} message={messageOf}>
        {({accounts}) => {
          if (accounts.length === 0) return <EmptyState icon={Bot} title={labels.t("serviceAccounts.none")}/>
          const shown = accounts.filter((account) => matches(account, filter))
          return (
            <div className="flex flex-col gap-4">
              <Filters filter={filter} onChange={setFilter}/>
              {shown.length === 0
                ? <EmptyState
                    title={labels.t("serviceAccounts.noMatch")}
                    action={<Button type="button" variant="outline" size="sm" onClick={() => setFilter(ALL)}>{labels.t("serviceAccounts.filter.all")}</Button>}
                  />
                : <Accounts accounts={shown}/>}
            </div>
          )
        }}
      </QueryState>
    </section>
  )
}

function Filters({filter, onChange}: { readonly filter: Filter; readonly onChange: (filter: Filter) => void }) {
  const labels = useLabels()
  const choice = <K extends "state" | "appPasswords">(part: K, label: string, options: readonly (readonly [Filter[K], string])[]) => (
    <Field label={label}>
      {(control) => (
        <select
          {...control} value={filter[part]} onChange={(event) => onChange({...filter, [part]: event.target.value})}
          className="h-9 w-full rounded-md border border-input bg-transparent px-3 text-sm shadow-xs outline-none focus-visible:border-ring focus-visible:ring-[3px] focus-visible:ring-ring/50"
        >
          <option value="">{labels.t("serviceAccounts.filter.all")}</option>
          {options.map(([value, text]) => <option key={value} value={value}>{labels.t(text)}</option>)}
        </select>
      )}
    </Field>
  )
  return (
    <div role="search" className="grid gap-3 sm:grid-cols-3">
      <Field label="serviceAccounts.search">
        {(control) => <Input {...control} type="search" value={filter.name} onChange={(event) => onChange({...filter, name: event.target.value})}/>}
      </Field>
      {choice("state", "serviceAccounts.filter.state", [["enabled", "serviceAccounts.enabled"], ["disabled", "serviceAccounts.disabled"]])}
      {choice("appPasswords", "serviceAccounts.filter.appPasswords", [["allowed", "serviceAccounts.appPasswords.allowed"], ["refused", "serviceAccounts.appPasswords.refused"]])}
    </div>
  )
}

function Accounts({accounts}: { readonly accounts: readonly Account[] }) {
  const client = useAppPasswordsClient()
  const labels = useLabels()
  const mayGet = useCanCall(client, "serviceAccounts.get").allowed
  return (
    <Table aria-label={labels.t("serviceAccounts.table")}>
      <TableHeader>
        <TableRow>
          {(["name", "description", "state", "appPasswords", "createdAt"] as const).map((column) => (
            <TableHead key={column}>{labels.t(`serviceAccounts.column.${column}`)}</TableHead>
          ))}
        </TableRow>
      </TableHeader>
      <TableBody>
        {accounts.map(({id, name, description, disabledAt, allowsAppPasswords, createdAt}) => (
          <TableRow key={id}>
            <TableCell className="max-w-xs font-medium wrap-anywhere">
              {mayGet
                ? <ShellLink module={Modules.AppPasswords} to="~/$accountId" params={{accountId: id}} className="underline-offset-4 hover:underline">{name}</ShellLink>
                : name}
            </TableCell>
            <TableCell className="max-w-md whitespace-normal text-muted-foreground wrap-anywhere">{description}</TableCell>
            <TableCell><StateBadge disabledAt={disabledAt}/></TableCell>
            <TableCell>{labels.t(`serviceAccounts.appPasswords.${allowsAppPasswords ? "allowed" : "refused"}`)}</TableCell>
            <TableCell><RelativeTime value={createdAt}/></TableCell>
          </TableRow>
        ))}
      </TableBody>
    </Table>
  )
}

export function StateBadge({disabledAt}: Pick<Account, "disabledAt">) {
  const labels = useLabels()
  return (disabledAt ?? null) === null
    ? <Badge variant="secondary">{labels.t("serviceAccounts.enabled")}</Badge>
    : <Badge variant="destructive">{labels.t("serviceAccounts.disabled")}</Badge>
}
