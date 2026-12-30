// The tenants of the application (ADR-0327): their state, a form that creates one, and what an operator does to one. Each action
// shows to a caller who may call it and on a tenant whose state allows it.
import {useState} from "react"
import {
  Badge,
  Button,
  CommandForm,
  DataTable,
  Dialog,
  DialogContent,
  DialogDescription,
  DialogHeader,
  DialogTitle,
  EmptyState,
  ErrorState,
  PageHeader,
  RefreshButton,
  RelativeTime,
  TextField,
  defineColumns,
  useConfirmDialog,
} from "@swimmesberger/elarion-ui"
import {classifyError, type ErrorView} from "@swimmesberger/elarion-ui-headless"
import {useCanCall, useCommand, useCommandForm, useLabels, useList} from "@swimmesberger/elarion-ui-headless/react"
import {useTenantsClient} from "./generated/module-client.js"
import type {RpcMethods} from "./generated/rpc-types.js"

type Tenant = RpcMethods["tenants.list"]["result"]["tenants"][number]

const CODES: Readonly<Record<string, string>> = {
  "tenants.whole_application_required": "tenants.error.wholeApplicationRequired",
  "tenants.not_found": "tenants.error.notFound",
  "tenants.exists": "tenants.error.exists",
  "tenants.invalid_request": "tenants.error.invalidRequest",
  "tenants.wrong_state": "tenants.error.wrongState",
}

const messageOf = (error: unknown): string | undefined => CODES[classifyError(error).code]

export function TenantsPage() {
  const client = useTenantsClient()
  const labels = useLabels()
  const list = useList(client, "tenants.list", {paging: "none", rows: (result) => result.tenants, rowKey: ({id}) => id})
  const [creating, setCreating] = useState(false)
  const [error, setError] = useState<ErrorView | undefined>(undefined)
  const {confirm, dialog} = useConfirmDialog()
  const suspend = useCommand(client, "tenants.suspend", {
    notifyErrors: false, successMessage: ({id}) => labels.t("tenants.suspended", {id}), onError: setError,
  })
  const activate = useCommand(client, "tenants.activate", {
    notifyErrors: false, successMessage: ({id}) => labels.t("tenants.activated", {id}), onError: setError,
  })
  const migrate = useCommand(client, "tenants.migrate", {
    notifyErrors: false, successMessage: ({id}) => labels.t("tenants.migrated", {id}), onError: setError,
  })
  // A creation that failed half way is completed by the same call.
  const finish = useCommand(client, "tenants.create", {
    notifyErrors: false, successMessage: ({id}) => labels.t("tenants.created", {id}), onError: setError,
  })
  const mayCreate = useCanCall(client, "tenants.create").allowed
  const maySuspend = useCanCall(client, "tenants.suspend").allowed
  const mayActivate = useCanCall(client, "tenants.activate").allowed
  const mayMigrate = useCanCall(client, "tenants.migrate").allowed
  const isPending = [suspend, activate, migrate, finish].some((command) => command.isPending)
  const run = (action: () => unknown) => () => {
    setError(undefined)
    void action()
  }
  const button = (label: string, action: () => unknown) => (
    <Button type="button" size="sm" variant="outline" disabled={isPending} onClick={run(action)}>{labels.t(label)}</Button>
  )
  const columns = defineColumns<Tenant>((c) => [
    c.custom("id", {label: "tenants.column.id", cell: ({id}) => <span className="font-mono">{id}</span>}),
    c.custom("name", {label: "tenants.column.name", cell: ({name}) => name ?? <span className="text-muted-foreground">{labels.t("tenants.noName")}</span>}),
    c.custom("state", {label: "tenants.column.state", cell: (tenant) => <State tenant={tenant}/>}),
    c.custom("createdAt", {label: "tenants.column.createdAt", cell: ({createdAt}) => <RelativeTime value={createdAt}/>}),
    c.custom("changedAt", {label: "tenants.column.changedAt", cell: ({changedAt}) => <RelativeTime value={changedAt}/>}),
    ...(mayCreate || maySuspend || mayActivate || mayMigrate ? [c.custom("actions", {
      label: "elarion.action.actions",
      cell: ({id, name, state, isBehind}) => (
        <span className="flex gap-2">
          {mayCreate && state === "Provisioning" && button("tenants.finish", () => finish.submit({id, name}))}
          {mayMigrate && isBehind && button("tenants.migrate", () => migrate.submit({id}))}
          {mayActivate && state === "Suspended" && button("tenants.activate", () => activate.submit({id}))}
          {maySuspend && state === "Active" && button("tenants.suspend", async () => {
            if (await confirm({
              title: labels.t("tenants.suspend.title", {id}), description: labels.t("tenants.suspend.what"),
              confirmLabel: "tenants.suspend", destructive: true,
            })) await suspend.submit({id})
          })}
        </span>
      ),
    })] : []),
  ])
  const refusal = list.error === undefined ? undefined : messageOf(list.error)
  return (
    <section>
      <PageHeader
        title={labels.t("tenants.title")} description={labels.t("tenants.intro")}
        actions={
          <>
            <RefreshButton fetching={list.isFetching} onClick={list.refetch}/>
            {mayCreate && refusal === undefined && <Button type="button" onClick={run(() => setCreating(true))}>{labels.t("tenants.create")}</Button>}
          </>
        }
      />
      {error !== undefined && <ErrorState compact error={error} message={messageOf(error)} className="mb-3"/>}
      {refusal !== undefined
        ? <ErrorState error={list.error} message={refusal} onRetry={list.refetch}/>
        : <DataTable list={list} columns={columns} label={labels.t("tenants.table")} empty={<EmptyState title={labels.t("tenants.none")}/>}/>}
      <Dialog open={creating} onOpenChange={setCreating}>
        <DialogContent>
          <DialogHeader>
            <DialogTitle>{labels.t("tenants.create.title")}</DialogTitle>
            <DialogDescription>{labels.t("tenants.create.what")}</DialogDescription>
          </DialogHeader>
          <CreateForm onDone={() => setCreating(false)}/>
        </DialogContent>
      </Dialog>
      {dialog}
    </section>
  )
}

function State({tenant: {state, isBehind}}: { readonly tenant: Tenant }) {
  const labels = useLabels()
  return (
    <span className="flex flex-wrap gap-1">
      <Badge variant={state === "Active" ? "secondary" : "outline"}>{labels.t(`tenants.state.${state}`)}</Badge>
      {isBehind && <Badge variant="destructive" title={labels.t("tenants.behind.why")}>{labels.t("tenants.behind")}</Badge>}
    </span>
  )
}

function CreateForm({onDone}: { readonly onDone: () => void }) {
  const client = useTenantsClient()
  const labels = useLabels()
  const create = useCommand(client, "tenants.create", {
    notifyErrors: false, successMessage: ({id}) => labels.t("tenants.created", {id}), onSuccess: onDone,
  })
  const form = useCommandForm(create, {
    initialValues: {id: "", name: ""},
    toParams: ({id, name}) => ({id: id.trim(), name: name.trim() === "" ? null : name.trim()}),
  })
  return (
    <CommandForm
      form={form} submitLabel="tenants.create.submit" aria-label={labels.t("tenants.create.title")}
      actions={<Button type="button" variant="outline" disabled={form.isSubmitting} onClick={onDone}>{labels.t("elarion.action.cancel")}</Button>}
    >
      <TextField name="id" label="tenants.create.id" description={labels.t("tenants.create.id.what")} autoComplete="off"/>
      <TextField name="name" label="tenants.create.name" description={labels.t("tenants.create.name.what")} autoComplete="off"/>
      {create.error !== undefined && <ErrorState compact error={create.error} message={messageOf(create.error)}/>}
    </CommandForm>
  )
}
