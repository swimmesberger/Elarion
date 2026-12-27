// One command's form in a dialog: a device's name, its kind, a new device.
import type {ReactNode} from "react"
import {Button, CommandForm, Dialog, DialogContent, DialogDescription, DialogHeader, DialogTitle} from "@swimmesberger/elarion-ui"
import {useCommand, useCommandForm, useLabels} from "@swimmesberger/elarion-ui-headless/react"
import {useDevicesClient} from "./generated/module-client.js"
import type {Device, DevicesMethods} from "./types.js"
import {DevicesError} from "./parts.js"

type FormMethod = "devices.create" | "devices.rename" | "devices.assignKind"
type Values<M extends FormMethod> = Partial<DevicesMethods[M]["params"]>

export function FormDialog<M extends FormMethod>({method, title, description, submitLabel, initialValues, open, onOpenChange, onDone, children}: {
  readonly method: M
  readonly title: string
  readonly description?: string
  readonly submitLabel: string
  readonly initialValues: Values<M>
  readonly open: boolean
  readonly onOpenChange: (open: boolean) => void
  readonly onDone?: (device: Device) => void
  readonly children: ReactNode
}) {
  const labels = useLabels()
  return (
    <Dialog open={open} onOpenChange={onOpenChange}>
      <DialogContent>
        <DialogHeader>
          <DialogTitle>{labels.t(title)}</DialogTitle>
          {description !== undefined && <DialogDescription>{labels.t(description)}</DialogDescription>}
        </DialogHeader>
        <Form method={method} submitLabel={submitLabel} initialValues={initialValues} onClose={() => onOpenChange(false)} onDone={onDone}>
          {children}
        </Form>
      </DialogContent>
    </Dialog>
  )
}

// Mounted while the dialog is open, so what was typed and what failed are gone the next time.
function Form({method, submitLabel, initialValues, onClose, onDone, children}: {
  readonly method: FormMethod
  readonly submitLabel: string
  readonly initialValues: Values<FormMethod>
  readonly onClose: () => void
  readonly onDone: ((device: Device) => void) | undefined
  readonly children: ReactNode
}) {
  const labels = useLabels()
  const command = useCommand(useDevicesClient(), method, {
    notifyErrors: false,
    onSuccess: (device) => {
      onClose()
      onDone?.(device)
    },
  })
  const form = useCommandForm(command, {initialValues, resetOnSuccess: false})
  // A rule of the module names no field, and the form shows only what stands at one.
  const isOnTheForm = form.formErrors.length > 0 || Object.keys(command.fieldErrors).length > 0
  return (
    <CommandForm
      form={form}
      submitLabel={submitLabel}
      actions={<Button type="button" variant="outline" onClick={onClose}>{labels.t("elarion.action.cancel")}</Button>}
    >
      {children}
      {command.error !== undefined && !isOnTheForm && <DevicesError compact error={command.error}/>}
    </CommandForm>
  )
}
