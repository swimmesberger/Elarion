// Sending a signal: a form made from the signal's declaration, at once for the one the run waits for, and on request for the
// others, which the run keeps until it waits for them.
import {useState} from "react"
import {Button, CommandForm, ErrorState, Field, Select, SelectContent, SelectItem, SelectTrigger, SelectValue, ValueFormField} from "@swimmesberger/elarion-ui"
import {valueFieldSchema, valueToSend} from "@swimmesberger/elarion-ui-headless"
import {useCanCall, useCommand, useCommandForm, useLabels} from "@swimmesberger/elarion-ui-headless/react"
import {useWorkflowsClient} from "./generated/module-client.js"
import type {Said} from "./repairs.js"
import type {Run, Workflow, WorkflowSignal} from "./types.js"
import {errorText, has, isOpen, signalTitle, signalWords} from "./words.js"

export function Signals({run, workflow, say}: {
  readonly run: Run
  /** The workflow of the run, for its signals; unknown to a caller who may not list the workflows. */
  readonly workflow: Workflow | undefined
  readonly say: (said: Said) => void
}) {
  const labels = useLabels()
  const allowed = useCanCall(useWorkflowsClient(), "workflows.runs.signal").allowed
  const [chosen, setChosen] = useState<string | undefined>(undefined)
  const signals = workflow?.signals ?? []
  const awaited = run.waitsFor?.signal ?? undefined
  if (!allowed || !isOpen(run) || signals.length === 0) return null

  const title = (name: string) => signalTitle(labels, run.workflow, name)
  const signal = signals.find(({name}) => name === (chosen ?? awaited))
  if (signal === undefined) {
    return (
      <div>
        <Button type="button" size="sm" variant="outline" onClick={() => setChosen(signals[0]!.name)}>{labels.t("workflows.signal.other")}</Button>
      </div>
    )
  }
  const heading = labels.t("workflows.signal.title", {signal: title(signal.name)})
  return (
    <section aria-label={heading} className="flex max-w-xl flex-col gap-3 rounded-lg border p-4">
      <h2 className="text-sm font-medium">{heading}</h2>
      {signal.name !== awaited && <p className="text-sm text-muted-foreground">{labels.t("workflows.signal.early")}</p>}
      {signals.length > 1 && (
        <Field label="workflows.signal.which">
          {(control) => (
            <Select value={signal.name} onValueChange={setChosen}>
              <SelectTrigger {...control} className="w-full"><SelectValue/></SelectTrigger>
              <SelectContent>{signals.map(({name}) => <SelectItem key={name} value={name}>{title(name)}</SelectItem>)}</SelectContent>
            </Select>
          )}
        </Field>
      )}
      <SignalForm
        key={signal.name} run={run} signal={signal} heading={heading} say={say} onSent={() => setChosen(undefined)}
        onCancel={chosen === undefined ? undefined : () => setChosen(undefined)}
      />
    </section>
  )
}

function SignalForm({run, signal: {name, value: field}, heading, say, onSent, onCancel}: {
  readonly run: Run
  readonly signal: WorkflowSignal
  readonly heading: string
  readonly say: (said: Said) => void
  readonly onSent: () => void
  /** Closes a form that the operator opened; the form of the signal the run waits for stays. */
  readonly onCancel: (() => void) | undefined
}) {
  const labels = useLabels()
  const command = useCommand(useWorkflowsClient(), "workflows.runs.signal", {
    notifyErrors: false,
    onSuccess: ({outcome}) => {
      say({text: `workflows.signal.outcome.${outcome}`})
      onSent()
    },
  })
  const form = useCommandForm(command, {
    initialValues: {value: undefined} as { value: unknown },
    schema: valueFieldSchema("value", field),
    toParams: ({value}) => ({id: run.id, signal: name, value: valueToSend(field, value)}),
  })
  const {error} = command
  return (
    <CommandForm
      form={form} submitLabel="workflows.signal.send" aria-label={heading}
      actions={onCancel !== undefined && <Button type="button" variant="outline" onClick={onCancel}>{labels.t("elarion.action.cancel")}</Button>}
    >
      <ValueFormField field={field} name="value" label="workflows.signal.value" labelPrefix={signalWords(run.workflow, name)}/>
      {has(error) && error.kind !== "validation" && <ErrorState compact error={error} message={errorText(error)}/>}
    </CommandForm>
  )
}
