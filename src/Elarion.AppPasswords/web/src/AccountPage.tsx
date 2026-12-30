// One service account: what it may do in effect and why, and what a person does to it (spec 0168, FR-006, FR-013 and FR-014).
import {useState} from "react"
import {useQuery} from "@tanstack/react-query"
import {
  Button, ConfirmDialog, CopyButton, ErrorState, Fact, Facts, PageHeader, QueryState, RefreshButton, RelatedLinks, RelativeTime,
} from "@swimmesberger/elarion-ui"
import type {ErrorView} from "@swimmesberger/elarion-ui-headless"
import {useOptionalContributions} from "@swimmesberger/elarion-contributions/react"
import {RecordLink, ShellLink, shellRecordPages, useCanCall, useCommand, useLabels, useShell} from "@swimmesberger/elarion-ui-headless/react"
import {ChangeForm} from "./AccountForm.js"
import {StateBadge} from "./AccountsPage.js"
import {useAppPasswordsClient} from "./generated/module-client.js"
import {Modules} from "./generated/vocabulary.js"
import {messageOf} from "./refusals.js"
import {RightsTable} from "./RightsTable.js"
import type {AccountView} from "./types.js"

export function AccountPage({id}: { readonly id: string }) {
  const client = useAppPasswordsClient()
  const labels = useLabels()
  const [changing, setChanging] = useState(false)
  const [error, setError] = useState<ErrorView | undefined>(undefined)
  const query = useQuery({
    queryKey: ["serviceAccounts.get", {id}],
    queryFn: ({signal}) => client.call("serviceAccounts.get", {id}, {signal}),
  })
  const view = query.data
  return (
    <section>
      <PageHeader
        back={<ShellLink module={Modules.AppPasswords} to="~/" className="hover:text-foreground">{labels.t("serviceAccounts.back")}</ShellLink>}
        title={view?.account.name ?? labels.t("serviceAccounts.title")}
        status={view !== undefined && <StateBadge disabledAt={view.account.disabledAt}/>}
        description={view?.account.description}
        actions={!changing && (
          <>
            <RefreshButton fetching={query.isFetching} onClick={() => void query.refetch()}/>
            {view !== undefined && <Actions view={view} onChange={() => setChanging(true)} onError={setError}/>}
          </>
        )}
      />
      {error !== undefined && <ErrorState compact error={error} message={messageOf(error)} className="mb-3"/>}
      <QueryState query={query} message={messageOf}>
        {(current) => changing
          ? <ChangeForm view={current} onDone={() => setChanging(false)} onReload={() => {
              setChanging(false)
              void query.refetch()
            }}/>
          : <Details view={current}/>}
      </QueryState>
    </section>
  )
}

function Details({view: {account, appPasswords, rights}}: { readonly view: AccountView }) {
  const labels = useLabels()
  const {id, allowsAppPasswords, createdAt, disabledAt} = account
  // The page of the agents, when the application has it (spec 0168, FR-015). An account with app passwords is no agent.
  const hasAgentPage = useOptionalContributions(shellRecordPages).some(({resource}) => resource === "independentAgents")
  return (
    <div className="flex flex-col gap-6">
      <Facts>
        <Fact label="serviceAccounts.column.appPasswords">
          {allowsAppPasswords
            ? labels.t("serviceAccounts.appPasswords.owned", {count: labels.formatNumber(appPasswords)})
            : labels.t("serviceAccounts.appPasswords.refused")}
        </Fact>
        {hasAgentPage && !allowsAppPasswords && (
          <Fact label="serviceAccounts.agent">
            <RecordLink resource="independentAgents" id={id} className="underline-offset-4 hover:underline">{labels.t("serviceAccounts.agent.open")}</RecordLink>
          </Fact>
        )}
        <Fact label="serviceAccounts.column.createdAt"><RelativeTime value={createdAt}/></Fact>
        {(disabledAt ?? null) !== null && <Fact label="serviceAccounts.disabledAt"><RelativeTime value={disabledAt!}/></Fact>}
        <Fact label="serviceAccounts.id" action={<CopyButton text={id} what="serviceAccounts.copy.id"/>}><span className="font-mono text-xs">{id}</span></Fact>
      </Facts>
      <RelatedLinks resource="serviceAccounts" id={id}/>
      <section className="flex flex-col gap-2">
        <h2 className="text-sm font-medium">{labels.t("serviceAccounts.rights")}</h2>
        <RightsTable rights={rights}/>
      </section>
    </div>
  )
}

function Actions({view: {account, appPasswords}, onChange, onError}: {
  readonly view: AccountView
  readonly onChange: () => void
  readonly onError: (error: ErrorView | undefined) => void
}) {
  const client = useAppPasswordsClient()
  const labels = useLabels()
  const {navigation} = useShell()
  const [asking, setAsking] = useState<"disable" | "delete" | undefined>(undefined)
  const {id, name} = account
  const isDisabled = (account.disabledAt ?? null) !== null
  const disable = useCommand(client, "serviceAccounts.disable", {
    notifyErrors: false, successMessage: labels.t("serviceAccounts.disable.done", {name}), onError,
  })
  const enable = useCommand(client, "serviceAccounts.enable", {
    notifyErrors: false, successMessage: labels.t("serviceAccounts.enable.done", {name}), onError,
  })
  const remove = useCommand(client, "serviceAccounts.delete", {
    notifyErrors: false, successMessage: "serviceAccounts.delete.done", onError,
    onSuccess: () => navigation.navigate("~/", {module: Modules.AppPasswords}),
  })
  // The form needs to know what can be given.
  const mayUpdate = useCanCall(client, "serviceAccounts.update").allowed
  const mayListPermissions = useCanCall(client, "serviceAccounts.permissions.list").allowed
  const isPending = [disable, enable, remove].some((command) => command.isPending)
  const button = (label: string, action: () => unknown) => (
    <Button type="button" size="sm" variant="outline" disabled={isPending} onClick={() => {
      onError(undefined)
      void action()
    }}>{labels.t(label)}</Button>
  )
  const passwords = appPasswords === 0 ? "" : appPasswords === 1 ? ".one" : ".many"
  return (
    <>
      {mayUpdate && mayListPermissions && button("serviceAccounts.change", onChange)}
      {isDisabled
        ? enable.allowed.allowed && button("serviceAccounts.enable", () => enable.submit({id}))
        : disable.allowed.allowed && button("serviceAccounts.disable", () => setAsking("disable"))}
      {remove.allowed.allowed && button("serviceAccounts.delete", () => setAsking("delete"))}
      <ConfirmDialog
        open={asking === "disable"} onOpenChange={(open) => setAsking(open ? "disable" : undefined)}
        request={{title: labels.t("serviceAccounts.disable.title", {name}), description: "serviceAccounts.disable.what", confirmLabel: "serviceAccounts.disable"}}
        onConfirm={() => disable.submit({id})}
      />
      <ConfirmDialog
        open={asking === "delete"} onOpenChange={(open) => setAsking(open ? "delete" : undefined)}
        request={{
          title: labels.t("serviceAccounts.delete.title", {name}),
          description: labels.t(`serviceAccounts.delete.what${passwords}`, {count: labels.formatNumber(appPasswords)}),
          confirmLabel: "serviceAccounts.delete", destructive: true,
        }}
        onConfirm={() => remove.submit({id})}
      />
    </>
  )
}
