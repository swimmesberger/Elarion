// The form that changes one setting, made from its field. It keeps what was typed while the setting changes elsewhere: the page
// then shows the value in force beside it, and saving again names the version that was shown (spec 0163, FR-017 and FR-033).
import {useState} from "react"
import {Alert, Button, CommandForm, ErrorState, ValueFormField} from "@swimmesberger/elarion-ui"
import {valueFieldSchema, valueToSend} from "@swimmesberger/elarion-ui-headless"
import {useCommandForm, useLabels, type CommandHandle} from "@swimmesberger/elarion-ui-headless/react"
import type {RpcMethods} from "./generated/rpc-types.js"
import type {Setting} from "./types.js"
import {Value} from "./Value.js"
import {has, wordsOf} from "./words.js"

type SetSetting = RpcMethods["settings.set"]

export function ChangeForm({setting, command, onDone}: {
  /** The setting as it is now. */
  readonly setting: Setting
  readonly command: CommandHandle<SetSetting["params"], SetSetting["result"]>
  /** The value is stored, or the person gave up. */
  readonly onDone: () => void
}) {
  const labels = useLabels()
  const [opened] = useState(setting)
  const {key, field, isSecret, version} = setting
  const form = useCommandForm(command, {
    initialValues: {value: isSecret ? undefined : setting.value ?? undefined} as { value: unknown },
    resetOnSuccess: false,
    schema: valueFieldSchema("value", opened.field),
    toParams: ({value}) => ({key, value: valueToSend(field, value), version}),
  })
  const submit: typeof form.submit = async (event) => {
    const outcome = await form.submit(event)
    if (outcome?.status === "succeeded") onDone()
    return outcome
  }
  // While a value is stored the list may already hold it, and that is no change of somebody else.
  const changedElsewhere = version !== opened.version && command.status !== "pending" && command.status !== "succeeded"
  return (
    <CommandForm
      form={{...form, submit}} submitLabel="settings.form.save" aria-label={labels.t("settings.form")} className="max-w-xl"
      actions={<Button type="button" variant="outline" disabled={form.isSubmitting} onClick={onDone}>{labels.t("elarion.action.cancel")}</Button>}
    >
      {changedElsewhere && (
        <Alert role="alert" variant="warning" title={labels.t("settings.conflict")}>
          <div className="my-1">{labels.t("settings.conflict.inForce")} <Value setting={setting}/></div>
          {isSecret && has(setting.changedAt) && <p>{labels.t("settings.changedAt")} {labels.formatDateTime(setting.changedAt)}</p>}
          <p>{labels.t("settings.conflict.what")}</p>
        </Alert>
      )}
      <ValueFormField
        field={field} name="value" label="settings.form.value" labelPrefix={wordsOf(key)} secret={isSecret}
        description={isSecret && setting.hasValue ? labels.t("settings.form.secret") : undefined}
      />
      {has(command.error) && command.error.kind !== "validation" && !changedElsewhere && <ErrorState error={command.error} compact/>}
    </CommandForm>
  )
}
