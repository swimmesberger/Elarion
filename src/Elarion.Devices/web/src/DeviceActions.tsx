// What an operator does with a device. Each action is offered to a caller who may call its operation, in the states that
// allow it; what takes the device away asks first.
import {useState} from "react"
import {EllipsisVertical, QrCode as PairIcon} from "lucide-react"
import {
  Button, DropdownMenu, DropdownMenuContent, DropdownMenuItem, DropdownMenuSeparator, DropdownMenuTrigger, TextField, useConfirmDialog,
} from "@swimmesberger/elarion-ui"
import {useCommand, useLabels} from "@swimmesberger/elarion-ui-headless/react"
import {useDevicesClient} from "./generated/module-client.js"
import type {Device} from "./types.js"
import {FormDialog} from "./FormDialog.js"
import {KindField} from "./KindField.js"

type Form = "devices.rename" | "devices.assignKind"

export function DeviceActions({device, onPair}: { readonly device: Device; readonly onPair: () => void }) {
  const client = useDevicesClient()
  const labels = useLabels()
  const {confirm, dialog} = useConfirmDialog()
  const [form, setForm] = useState<Form | undefined>(undefined)
  // The dialog shows what a call that asks first failed with; unblocking asks nothing, so the shell says it.
  const block = useCommand(client, "devices.block", {notifyErrors: false})
  const unblock = useCommand(client, "devices.unblock")
  const retire = useCommand(client, "devices.retire", {notifyErrors: false})
  const mayPair = useCommand(client, "devices.issueCode").allowed.allowed
  const mayRename = useCommand(client, "devices.rename").allowed.allowed
  const mayAssign = useCommand(client, "devices.assignKind").allowed.allowed
  const params = {id: device.id}
  const isRetired = device.state === "Retired"

  const changes = [
    !isRetired && mayRename && {key: "rename", run: () => setForm("devices.rename")},
    !isRetired && device.needsKind && mayAssign && {key: "assignKind", run: () => setForm("devices.assignKind")},
    device.state === "Blocked" && unblock.allowed.allowed && {key: "unblock", run: () => void unblock.submit(params)},
  ].filter((action) => action !== false)
  const removals = [
    device.state === "Active" && block.allowed.allowed && {
      key: "block",
      run: () => void confirm({
        title: "devices.block.title", description: "devices.block.description", confirmLabel: "devices.block.action", destructive: true,
      }, () => block.submit(params)),
    },
    !isRetired && retire.allowed.allowed && {
      key: "retire",
      run: () => void confirm({
        title: "devices.retire.title", description: "devices.retire.description", confirmLabel: "devices.retire.action", destructive: true,
        requiredText: device.name,
      }, () => retire.submit(params)),
    },
  ].filter((action) => action !== false)

  return (
    <>
      {mayPair && (device.state === "Pending" || device.state === "Active") && (
        <Button size="sm" variant={device.state === "Pending" ? "default" : "outline"} onClick={onPair}>
          <PairIcon aria-hidden/>
          {labels.t(device.state === "Pending" ? "devices.pairing.open" : "devices.pairing.openAgain")}
        </Button>
      )}
      {changes.length + removals.length > 0 && (
        <DropdownMenu>
          <DropdownMenuTrigger asChild>
            <Button size="sm" variant="outline">
              <EllipsisVertical aria-hidden/>
              <span className="sr-only">{labels.t("elarion.action.actions")}</span>
            </Button>
          </DropdownMenuTrigger>
          <DropdownMenuContent align="end">
            {changes.map(({key, run}) => <DropdownMenuItem key={key} onSelect={run}>{labels.t(`devices.${key}.action`)}</DropdownMenuItem>)}
            {changes.length > 0 && removals.length > 0 && <DropdownMenuSeparator/>}
            {removals.map(({key, run}) => <DropdownMenuItem key={key} variant="destructive" onSelect={run}>{labels.t(`devices.${key}.action`)}</DropdownMenuItem>)}
          </DropdownMenuContent>
        </DropdownMenu>
      )}
      {dialog}
      <FormDialog
        method="devices.rename"
        title="devices.rename.title"
        submitLabel="devices.rename.action"
        initialValues={{id: device.id, name: device.name}}
        open={form === "devices.rename"}
        onOpenChange={(open) => setForm(open ? "devices.rename" : undefined)}
      >
        <TextField name="name" label="devices.name" autoComplete="off"/>
      </FormDialog>
      <FormDialog
        method="devices.assignKind"
        title="devices.assignKind.title"
        description="devices.assignKind.description"
        submitLabel="devices.assignKind.action"
        initialValues={{id: device.id}}
        open={form === "devices.assignKind"}
        onOpenChange={(open) => setForm(open ? "devices.assignKind" : undefined)}
      >
        <KindField name="kind"/>
      </FormDialog>
    </>
  )
}
