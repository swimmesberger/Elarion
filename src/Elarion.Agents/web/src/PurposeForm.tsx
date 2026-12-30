// The form for the purpose of an agent: its instructions, what it hears and when it wakes by the clock (spec 0167, FR-044, FR-045 and
// FR-057). The change is previewed, so the person sees the next times of the schedule and what they cost before anything is stored,
// and sent with the version the form was opened on, so nobody undoes what somebody else changed in between.
import {useId, useState} from "react"
import {
  Alert, Button, Checkbox, CommandForm, ErrorState, FormField, Input, PreviewDialog, TextareaField,
} from "@swimmesberger/elarion-ui"
import {useCommand, useCommandForm, useLabels, type FieldBinding} from "@swimmesberger/elarion-ui-headless/react"
import {useIndependentAgentsClient} from "./generated/module-client.js"
import {ALSO} from "./queries.js"
import {messageOf, wasChanged} from "./refusals.js"
import type {Agent, Limits, Purpose, UpdatedAgent} from "./types.js"
import {has} from "./words.js"

export function PurposeForm({agent, limits, onDone, onReload}: {
  /** The agent as it was when the form opened. */
  readonly agent: Agent
  readonly limits: Limits
  /** The change is stored, or the person gave up. */
  readonly onDone: () => void
  /** Shows the agent as it is now, after somebody else changed it. */
  readonly onReload: () => void
}) {
  const client = useIndependentAgentsClient()
  const labels = useLabels()
  // The page reads the agent again while the form is open; the form stays with what the person saw.
  const [opened] = useState(agent)
  const update = useCommand(client, "independentAgents.update", {
    preview: true, notifyErrors: false, invalidate: ALSO,
    successMessage: labels.t("independentAgents.changed", {name: opened.name}), onSuccess: onDone,
  })
  const form = useCommandForm(update, {
    initialValues: {
      serviceAccountId: opened.serviceAccountId, version: opened.version, instructions: opened.instructions,
      mutedOccasions: [...opened.mutedOccasions], schedule: opened.schedule ?? null,
    } as Purpose,
    resetOnSuccess: false,
  })
  const {error} = update
  return (
    <>
      <CommandForm
        form={form} submitLabel="independentAgents.form.submit" aria-label={labels.t("independentAgents.form")} className="max-w-3xl"
        actions={<Button type="button" variant="outline" disabled={form.isSubmitting} onClick={onDone}>{labels.t("elarion.action.cancel")}</Button>}
      >
        <TextareaField name="instructions" label="independentAgents.instructions" description={labels.t("independentAgents.instructions.what")}/>
        <Hearing agent={opened} muted={form.values.mutedOccasions} onChange={form.field("mutedOccasions").onChange}/>
        <FormField name="schedule" label="independentAgents.schedule.cron" description={labels.t("independentAgents.schedule.what")}>
          {(field, {required: _required, ...control}) => <ScheduleInput field={field} control={control}/>}
        </FormField>
        {error !== undefined && error.kind !== "validation" && (
          wasChanged(error)
            ? (
              <Alert role="alert" variant="warning" title={labels.t("independentAgents.conflict")}>
                <p>{labels.t("independentAgents.conflict.what")}</p>
                <Button type="button" size="sm" variant="outline" onClick={onReload}>{labels.t("independentAgents.conflict.reload")}</Button>
              </Alert>
            )
            : <ErrorState compact error={error} message={messageOf(error)}/>
        )}
      </CommandForm>
      <PreviewDialog command={update} title="independentAgents.preview">{(outcome) => <Preview outcome={outcome} limits={limits}/>}</PreviewDialog>
    </>
  )
}

// What the agent hears follows from the rights of its account, and a person can only take something away here.
function Hearing({agent: {occasions}, muted, onChange}: {
  readonly agent: Agent
  readonly muted: readonly string[]
  readonly onChange: (muted: string[]) => void
}) {
  const labels = useLabels()
  const id = useId()
  const known = new Set(occasions.map(({name}) => name))
  const set = (name: string, isHeard: boolean) => onChange(isHeard ? muted.filter((one) => one !== name) : [...muted, name])
  const rows = [
    ...occasions,
    // Muted while another version of the application declared it. It stays muted unless the person says otherwise.
    ...muted.filter((name) => !known.has(name)).map((name) => ({name, title: name, permission: "", holdsPermission: true})),
  ]
  return (
    <fieldset className="flex flex-col gap-2 rounded-lg border px-4 py-3">
      <legend className="px-1 text-sm font-medium">{labels.t("independentAgents.hears")}</legend>
      <p className="text-sm text-muted-foreground">{labels.t("independentAgents.form.hears.what")}</p>
      {rows.length === 0 && <p className="text-sm">{labels.t("independentAgents.occasions.none")}</p>}
      {rows.map(({name, title, permission, holdsPermission}) => {
        const isMuted = muted.includes(name)
        const why = !known.has(name) ? labels.t("independentAgents.hears.undeclared")
          : !holdsPermission ? labels.t("independentAgents.hears.notHeld", {permission}) : undefined
        return (
          <div key={name} className="flex items-start gap-2 text-sm">
            {/* One that its account may not know of can be muted as well, for the day it gets the right. */}
            <Checkbox
              id={`${id}-${name}`} checked={!isMuted} onCheckedChange={(checked) => set(name, checked === true)}
              aria-describedby={why === undefined ? undefined : `${id}-${name}-why`} className="mt-0.5"
            />
            <div className="min-w-0 wrap-anywhere">
              <label htmlFor={`${id}-${name}`}>{title}</label>
              {why !== undefined && <span id={`${id}-${name}-why`} className="block text-muted-foreground">{why}</span>}
            </div>
          </div>
        )
      })}
    </fieldset>
  )
}

function ScheduleInput({field, control}: { readonly field: FieldBinding; readonly control: Omit<React.ComponentProps<"input">, "ref"> }) {
  const labels = useLabels()
  const zones = useId()
  const schedule = field.value as Purpose["schedule"]
  // The zone stays while the expression is empty, which is no schedule.
  const [timeZone, setTimeZone] = useState(schedule?.timeZone ?? labels.timeZone ?? Intl.DateTimeFormat().resolvedOptions().timeZone)
  const cron = schedule?.cron ?? ""
  const change = (next: string, zone: string) => field.onChange(next.trim() === "" ? null : {cron: next, timeZone: zone})
  return (
    <div className="grid gap-2 sm:grid-cols-2">
      <Input
        {...control} value={cron} placeholder="0 7 * * 1-5" autoComplete="off" className="font-mono" onBlur={field.onBlur}
        onChange={(event) => change(event.target.value, timeZone)}
      />
      <Input
        aria-label={labels.t("independentAgents.schedule.timeZone")} value={timeZone} autoComplete="off" list={zones} disabled={cron === ""}
        onChange={(event) => {
          setTimeZone(event.target.value)
          change(cron, event.target.value)
        }}
      />
      <datalist id={zones}>{Intl.supportedValuesOf("timeZone").map((zone) => <option key={zone} value={zone}/>)}</datalist>
    </div>
  )
}

function Preview({outcome: {nextTimes, timesPerDay}, limits: {tasksPerDay}}: { readonly outcome: UpdatedAgent; readonly limits: Limits }) {
  const labels = useLabels()
  if (!has(nextTimes[0])) return <p className="text-sm">{labels.t("independentAgents.preview.noSchedule")}</p>
  const numbers = {count: labels.formatNumber(timesPerDay), limit: labels.formatNumber(tasksPerDay)}
  return (
    <div className="flex flex-col gap-3 text-sm">
      <p>{labels.t("independentAgents.preview.times")}</p>
      <ul className="flex flex-col gap-1">{nextTimes.map((time) => <li key={time}>{labels.formatDateTime(time)}</li>)}</ul>
      <p>{labels.t("independentAgents.preview.cost", numbers)}</p>
      {timesPerDay >= tasksPerDay && <Alert variant="warning">{labels.t("independentAgents.preview.limit", numbers)}</Alert>}
    </div>
  )
}
