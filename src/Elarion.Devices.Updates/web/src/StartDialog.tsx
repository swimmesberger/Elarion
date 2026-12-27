// How a release goes to the devices. The defaults are the server's: one device first, ten at once, three failures.
import {useState, type FormEvent, type ReactNode} from "react"
import {
  Button, Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle, ErrorState, Field, Input, Label, Textarea,
} from "@swimmesberger/elarion-ui"
import {useCommand, useLabels} from "@swimmesberger/elarion-ui-headless/react"
import {useDeviceUpdatesClient} from "./generated/module-client.js"
import type {Release} from "./types.js"
import {updatesErrorText} from "./errors.js"

export function StartDialog({release, name, onClose}: {
  readonly release: Release | undefined
  readonly name: string
  readonly onClose: () => void
}) {
  const labels = useLabels()
  return (
    <Dialog open={release !== undefined} onOpenChange={(open) => {
      if (!open) onClose()
    }}>
      <DialogContent>
        <DialogHeader>
          <DialogTitle>{labels.t("deviceUpdates.start.title", {name})}</DialogTitle>
          <DialogDescription>{labels.t("deviceUpdates.start.description")}</DialogDescription>
        </DialogHeader>
        {release !== undefined && <Form releaseId={release.id} onClose={onClose}/>}
      </DialogContent>
    </Dialog>
  )
}

function Form({releaseId, onClose}: { readonly releaseId: string; readonly onClose: () => void }) {
  const labels = useLabels()
  const start = useCommand(useDeviceUpdatesClient(), "deviceUpdates.rollouts.start", {notifyErrors: false, onSuccess: onClose})
  const [form, setForm] = useState(() => ({
    first: "1", firstDevices: "", atOnce: "10", stopAfter: "3", from: "02:00", to: "05:00",
    timeZone: Intl.DateTimeFormat().resolvedOptions().timeZone,
  }))
  const [hasWindow, setHasWindow] = useState(false)
  const set = (part: keyof typeof form) => (event: { target: { value: string } }) => setForm((current) => ({...current, [part]: event.target.value}))
  const firstDevices = form.firstDevices.split(/[\s,]+/).filter((id) => id !== "")
  const submit = (event: FormEvent) => {
    event.preventDefault()
    void start.submit({
      releaseId,
      options: {
        first: Number(form.first), firstDevices, atOnce: Number(form.atOnce), stopAfter: Number(form.stopAfter),
        window: hasWindow ? {from: `${form.from}:00`, to: `${form.to}:00`, timeZone: form.timeZone} : null,
      },
    })
  }
  const input = (part: keyof typeof form, props: { readonly type: string; readonly min?: number; readonly disabled?: boolean }, description?: ReactNode) => (
    <Field label={`deviceUpdates.start.${part}`} description={description}>
      {(control) => <Input {...control} {...props} required value={form[part]} onChange={set(part)}/>}
    </Field>
  )
  const explain = (part: "first" | "atOnce" | "stopAfter" | "firstDevices") => labels.t(`deviceUpdates.start.${part}.description`)
  return (
    <form onSubmit={submit} className="flex flex-col gap-4">
      <div className="grid items-start gap-4 sm:grid-cols-3">
        {input("first", {type: "number", min: 0, disabled: firstDevices.length > 0}, explain("first"))}
        {input("atOnce", {type: "number", min: 1}, explain("atOnce"))}
        {input("stopAfter", {type: "number", min: 1}, explain("stopAfter"))}
      </div>
      <Field label="deviceUpdates.start.firstDevices" description={explain("firstDevices")}>
        {(control) => <Textarea {...control} rows={2} value={form.firstDevices} onChange={set("firstDevices")} className="font-mono text-xs"/>}
      </Field>
      <Label className="flex items-center gap-2 font-normal">
        <input type="checkbox" checked={hasWindow} onChange={(event) => setHasWindow(event.target.checked)} className="size-4 accent-primary"/>
        {labels.t("deviceUpdates.start.window")}
      </Label>
      {hasWindow && (
        <div className="grid items-start gap-4 sm:grid-cols-3">
          {input("from", {type: "time"})}
          {input("to", {type: "time"})}
          {input("timeZone", {type: "text"})}
        </div>
      )}
      {start.error !== undefined && <ErrorState compact error={start.error} message={updatesErrorText(start.error)}/>}
      <DialogFooter>
        <Button type="button" variant="outline" onClick={onClose}>{labels.t("deviceUpdates.cancel")}</Button>
        <Button type="submit" disabled={start.isPending}>{labels.t("deviceUpdates.start.submit")}</Button>
      </DialogFooter>
    </form>
  )
}
