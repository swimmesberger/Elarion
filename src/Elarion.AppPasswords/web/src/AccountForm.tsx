// The form for a new account and for a change of one (spec 0168, FR-008, FR-009 and FR-013). A change is sent with the version the
// form was opened on, so nobody undoes what somebody else changed in between.
import {useState} from "react"
import {useQuery} from "@tanstack/react-query"
import {
  Alert, Button, CommandForm, ErrorState, QueryState, TextField, TextareaField, type CommandFormProps,
} from "@swimmesberger/elarion-ui"
import type {ErrorView} from "@swimmesberger/elarion-ui-headless"
import {useCommand, useCommandForm, useLabels} from "@swimmesberger/elarion-ui-headless/react"
import {useAppPasswordsClient} from "./generated/module-client.js"
import {Effect} from "./Effect.js"
import {messageOf, wasChanged} from "./refusals.js"
import {NOTHING, type Choice} from "./rights.js"
import {Option, RightsField} from "./RightsField.js"
import type {AccountView} from "./types.js"

interface Values {
  readonly name: string
  readonly description?: string | null
  readonly allowsAppPasswords: boolean
  readonly permissions: string[]
  readonly roles: string[]
}

// An empty description is none.
const tidy = <V extends Values>(values: V): V =>
  ({...values, name: values.name.trim(), description: (values.description ?? "").trim() || null})

export function CreateForm({allowsAppPasswords, onCreated, onCancel}: {
  readonly allowsAppPasswords: boolean
  readonly onCreated: (view: AccountView) => void
  readonly onCancel: () => void
}) {
  const client = useAppPasswordsClient()
  const labels = useLabels()
  const create = useCommand(client, "serviceAccounts.create", {
    notifyErrors: false, successMessage: ({account}) => labels.t("serviceAccounts.created", {name: account.name}), onSuccess: onCreated,
  })
  const form = useCommandForm(create, {
    initialValues: {name: "", description: null as string | null, allowsAppPasswords, permissions: [] as string[], roles: [] as string[]},
    resetOnSuccess: false, toParams: tidy,
  })
  return (
    <Fields
      form={form} error={create.error} stored={NOTHING} title="serviceAccounts.create.title"
      submitLabel="serviceAccounts.create.submit" onCancel={onCancel}
    />
  )
}

export function ChangeForm({view, onDone, onReload}: {
  /** The account as it was when the form opened. */
  readonly view: AccountView
  /** The change is stored, or the person gave up. */
  readonly onDone: () => void
  /** Shows the account as it is now, after somebody else changed it. */
  readonly onReload: () => void
}) {
  const client = useAppPasswordsClient()
  const labels = useLabels()
  // The page reads the account again while the form is open; the form stays with what the person saw.
  const [{account, version, permissions, roles}] = useState(view)
  const update = useCommand(client, "serviceAccounts.update", {
    notifyErrors: false, successMessage: (changed) => labels.t("serviceAccounts.changed", {name: changed.account.name}), onSuccess: onDone,
  })
  const form = useCommandForm(update, {
    initialValues: {
      id: account.id, version, name: account.name, description: account.description ?? null, allowsAppPasswords: account.allowsAppPasswords,
      permissions: [...permissions], roles: [...roles],
    },
    resetOnSuccess: false, toParams: tidy,
  })
  return (
    <Fields
      form={form} error={update.error} stored={{permissions, roles}} title="serviceAccounts.change.title"
      submitLabel="serviceAccounts.change.submit" onCancel={onDone} onReload={onReload}
    />
  )
}

function Fields<V extends Values>({form, error, stored, title, submitLabel, onCancel, onReload}: {
  readonly form: CommandFormProps<V>["form"]
  readonly error: ErrorView | undefined
  /** The rights of the stored account. */
  readonly stored: Choice
  readonly title: string
  readonly submitLabel: string
  readonly onCancel: () => void
  readonly onReload?: () => void
}) {
  const client = useAppPasswordsClient()
  const labels = useLabels()
  const query = useQuery({
    queryKey: ["serviceAccounts.permissions.list", {}],
    queryFn: ({signal}) => client.call("serviceAccounts.permissions.list", {}, {signal}),
  })
  const choice: Choice = form.values
  const pick = (next: Choice) => {
    form.field("permissions").onChange([...next.permissions])
    form.field("roles").onChange([...next.roles])
  }
  return (
    <QueryState query={query} message={messageOf}>
      {(offer) => (
        <CommandForm
          form={form} submitLabel={submitLabel} aria-label={labels.t(title)} className="max-w-3xl"
          actions={<Button type="button" variant="outline" disabled={form.isSubmitting} onClick={onCancel}>{labels.t("elarion.action.cancel")}</Button>}
        >
          <TextField name="name" label="serviceAccounts.form.name" autoComplete="off"/>
          <TextareaField name="description" label="serviceAccounts.form.description" description={labels.t("serviceAccounts.form.description.what")}/>
          <Option
            label={labels.t("serviceAccounts.form.appPasswords")} description={labels.t("serviceAccounts.form.appPasswords.what")}
            checked={form.values.allowsAppPasswords} onChange={form.field("allowsAppPasswords").onChange}
          />
          <RightsField offer={offer} stored={stored} value={choice} onChange={pick}/>
          <Effect offer={offer} stored={stored} value={choice}/>
          {error !== undefined && error.kind !== "validation" && (
            wasChanged(error) && onReload !== undefined
              ? (
                <Alert role="alert" variant="warning" title={labels.t("serviceAccounts.conflict")}>
                  <p>{labels.t("serviceAccounts.conflict.what")}</p>
                  <Button type="button" size="sm" variant="outline" onClick={onReload}>{labels.t("serviceAccounts.conflict.reload")}</Button>
                </Alert>
              )
              : <ErrorState compact error={error} message={messageOf(error)}/>
          )}
        </CommandForm>
      )}
    </QueryState>
  )
}
