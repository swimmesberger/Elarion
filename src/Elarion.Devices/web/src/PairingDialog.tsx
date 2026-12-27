// Pairing a device: issue a code, show it to the device or type it there, and see that it worked. The code lets somebody
// in, so it lives in this dialog's state alone, never in the query cache, and is gone when the dialog closes, when the
// device has paired and when the code no longer works.
import {useId, useState} from "react"
import {Alert, Button, Checkbox, CopyButton, Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle, Label} from "@swimmesberger/elarion-ui"
import {useCommand, useLabels, useNow} from "@swimmesberger/elarion-ui-headless/react"
import {useDevicesClient} from "./generated/module-client.js"
import type {Device, PairingCode} from "./types.js"
import {useKindContributions} from "./kinds.js"
import {DevicesError, DeviceTime, has} from "./parts.js"
import {QrCode} from "./QrCode.js"

/** What the open dialog knows of a code: the code, and when the device had paired and was refused before it. */
export interface OpenCode {
  readonly code: PairingCode
  readonly pairedBefore: string | null | undefined
  readonly refusedBefore: string | null | undefined
}

/** Whether the device paired since the code was issued. */
export function hasPaired(issued: OpenCode, device: Device | undefined): boolean {
  return device !== undefined && (device.pairedAt ?? null) !== (issued.pairedBefore ?? null)
}

export function PairingDialog({device, isGone, open, onOpenChange, issued, onIssued}: {
  readonly device: Device
  /** The device no longer exists: the chip that used the code is another device, and is that one again. */
  readonly isGone: boolean
  readonly open: boolean
  readonly onOpenChange: (open: boolean) => void
  /** The code that was issued here; the page follows the devices more closely while there is one. */
  readonly issued: OpenCode | undefined
  readonly onIssued: (issued: OpenCode | undefined) => void
}) {
  const labels = useLabels()
  const paired = issued !== undefined && hasPaired(issued, device)
  const close = () => {
    onIssued(undefined)
    onOpenChange(false)
  }
  return (
    <Dialog open={open} onOpenChange={(next) => (next ? onOpenChange(true) : close())}>
      <DialogContent>
        <DialogHeader>
          <DialogTitle>{labels.t("devices.pairing.title", {name: device.name})}</DialogTitle>
          <DialogDescription>{labels.t("devices.pairing.description")}</DialogDescription>
        </DialogHeader>
        {issued === undefined
          ? <Issue device={device} onIssued={onIssued} onCancel={close}/>
          : paired || isGone
            ? (
              <>
                <Alert role="status" variant="success" title={labels.t(isGone ? "devices.pairing.adopted" : "devices.pairing.done")}/>
                <DialogFooter><Button type="button" onClick={close}>{labels.t("devices.pairing.close")}</Button></DialogFooter>
              </>
            )
            : <ShownCode device={device} issued={issued} onAgain={() => onIssued(undefined)} onClose={close}/>}
      </DialogContent>
    </Dialog>
  )
}

function Issue({device, onIssued, onCancel}: {
  readonly device: Device
  readonly onIssued: (issued: OpenCode) => void
  readonly onCancel: () => void
}) {
  const labels = useLabels()
  const adoptId = useId()
  const [adopt, setAdopt] = useState(false)
  const issue = useCommand(useDevicesClient(), "devices.issueCode", {
    notifyErrors: false,
    onSuccess: (code) => onIssued({code, pairedBefore: device.pairedAt, refusedBefore: device.refusal?.at}),
  })
  return (
    <>
      {device.state === "Active" && <Alert variant="warning">{labels.t("devices.pairing.again")}</Alert>}
      <div className="flex items-start gap-3">
        <Checkbox id={adoptId} aria-describedby={`${adoptId}-more`} checked={adopt} onCheckedChange={(checked) => setAdopt(checked === true)}/>
        <div className="grid gap-1">
          <Label htmlFor={adoptId}>{labels.t("devices.pairing.adopt")}</Label>
          <p id={`${adoptId}-more`} className="text-sm text-muted-foreground">{labels.t("devices.pairing.adopt.description")}</p>
        </div>
      </div>
      <DevicesError compact error={issue.error}/>
      <DialogFooter>
        <Button type="button" variant="outline" onClick={onCancel}>{labels.t("elarion.action.cancel")}</Button>
        <Button type="button" disabled={issue.isPending} onClick={() => void issue.submit({id: device.id, adoptKnownHardware: adopt})}>
          {labels.t("devices.pairing.issue")}
        </Button>
      </DialogFooter>
    </>
  )
}

function ShownCode({device, issued: {code, refusedBefore}, onAgain, onClose}: {
  readonly device: Device
  readonly issued: OpenCode
  readonly onAgain: () => void
  readonly onClose: () => void
}) {
  const labels = useLabels()
  const now = useNow()
  const pairingText = useKindContributions(device.kind).find((contribution) => contribution.pairingText !== undefined)?.pairingText
  const revoke = useCommand(useDevicesClient(), "devices.revokeCodes", {notifyErrors: false, onSuccess: onClose})
  if (Date.parse(code.expiresAt) <= now) return (
    <>
      <Alert role="status" variant="warning" title={labels.t("devices.pairing.expired")}/>
      <DialogFooter><Button type="button" onClick={onAgain}>{labels.t("devices.pairing.issueAgain")}</Button></DialogFooter>
    </>
  )
  // Somebody stands next to the device and waits for what this says already.
  const refusal = has(device.refusal) && device.refusal.at !== refusedBefore ? device.refusal : undefined
  return (
    <>
      {refusal !== undefined && (
        <Alert role="alert" variant="warning" title={labels.t("devices.note.refused")}
          action={<Button type="button" size="sm" variant="outline" onClick={onAgain}>{labels.t("devices.pairing.issueAgain")}</Button>}>
          {labels.t("devices.pairing.refused")}
        </Alert>
      )}
      <div className="flex flex-col items-center gap-3">
        <QrCode text={pairingText?.(code) ?? code.code} label={labels.t("devices.pairing.qr")} className="size-48"/>
        <p className="flex items-center gap-1">
          <span className="font-mono text-2xl tracking-widest" data-testid="pairing-code">{code.code}</span>
          <CopyButton text={code.code} what="devices.pairing.code"/>
        </p>
        <p className="text-sm text-muted-foreground">{labels.t("devices.pairing.expires")} <DeviceTime value={code.expiresAt}/></p>
        <p role="status" className="text-sm">{labels.t("devices.pairing.waiting")}</p>
      </div>
      <DevicesError compact error={revoke.error}/>
      <DialogFooter>
        {revoke.allowed.allowed && (
          <Button type="button" variant="outline" disabled={revoke.isPending} onClick={() => void revoke.submit({id: device.id})}>
            {labels.t("devices.pairing.withdraw")}
          </Button>
        )}
        <Button type="button" onClick={onClose}>{labels.t("devices.pairing.close")}</Button>
      </DialogFooter>
    </>
  )
}
