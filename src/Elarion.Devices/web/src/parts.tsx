// Small parts the list and the device's page share.
import {RefreshCw} from "lucide-react"
import {Badge, Button, cn, ErrorState, RelativeTime, type ErrorStateProps} from "@swimmesberger/elarion-ui"
import {classifyError} from "@swimmesberger/elarion-ui-headless"
import {useLabels} from "@swimmesberger/elarion-ui-headless/react"
import type {Device, SentCommand} from "./client.js"

type Tone = "default" | "secondary" | "success" | "warning" | "destructive" | "outline"

const STATES: Readonly<Record<Device["state"], Tone>> = {Pending: "warning", Active: "secondary", Blocked: "destructive", Retired: "outline"}
const PRESENCES: Readonly<Record<Device["presence"], Tone>> = {Unknown: "outline", Online: "success", Offline: "destructive"}
const COMMANDS: Readonly<Record<SentCommand["state"], Tone>> = {
  Waiting: "secondary", Sent: "secondary", Running: "default", Succeeded: "success", Failed: "destructive", Expired: "warning", Cancelled: "outline",
}

/** Whether a device may sign in. */
export function StateBadge({state}: { readonly state: Device["state"] }) {
  const labels = useLabels()
  return <Badge variant={STATES[state]} data-state={state}>{labels.t(`devices.state.${state}`)}</Badge>
}

/** Whether a device is there. Nothing for one that nobody knows it of: not paired, blocked, or a kind without a limit. */
export function PresenceBadge({presence}: { readonly presence: Device["presence"] }) {
  const labels = useLabels()
  return presence === "Unknown" ? null : <Badge variant={PRESENCES[presence]} data-presence={presence}>{labels.t(`devices.presence.${presence}`)}</Badge>
}

/** What became of a command. */
export function CommandBadge({state}: { readonly state: SentCommand["state"] }) {
  const labels = useLabels()
  return <Badge variant={COMMANDS[state]} data-state={state}>{labels.t(`devices.commands.state.${state}`)}</Badge>
}

/** A time, or the page's sign for none. */
export function DeviceTime({value, exact}: { readonly value: string | null | undefined; readonly exact?: boolean }) {
  const labels = useLabels()
  return value === null || value === undefined ? <>{labels.t("devices.none")}</> : <RelativeTime value={value} exact={exact ?? true}/>
}

/** Reads the page again: the way to it in a host without client events. */
export function Refresh({fetching, onClick}: { readonly fetching: boolean; readonly onClick: () => void }) {
  const labels = useLabels()
  return (
    <Button type="button" variant="outline" size="sm" onClick={onClick} disabled={fetching}>
      <RefreshCw aria-hidden className={cn(fetching && "animate-spin")}/>
      {labels.t("devices.refresh")}
    </Button>
  )
}

const CODES: Readonly<Record<string, string>> = {
  "device.not_found": "devices.error.notFound",
  "device.state": "devices.error.state",
  "device.command_sent": "devices.error.commandSent",
  "device.command_not_found": "devices.error.commandNotFound",
  "device.kind_assigned": "devices.error.kindAssigned",
}

/** The module's text for an error of its own; undefined for any other. */
export function devicesErrorText(error: unknown): string | undefined {
  return CODES[classifyError(error).code]
}

/** Whether an error says that the device does not exist. */
export function isMissing(error: unknown): boolean {
  return has(error) && classifyError(error).code === "device.not_found"
}

/** Elarion's error state with the module's text for the module's codes. */
export function DevicesError({error, ...props}: Omit<ErrorStateProps, "message">) {
  return <ErrorState error={error} message={error === undefined || error === null ? undefined : devicesErrorText(error)} {...props}/>
}

/** A value as indented JSON. */
export function Json({value, label}: { readonly value: unknown; readonly label?: string }) {
  return <pre aria-label={label} className="max-h-96 overflow-auto rounded-md border bg-muted/40 p-3 font-mono text-xs">{JSON.stringify(value, null, 2)}</pre>
}

/** Whether an optional value is there. */
export function has<T>(value: T | null | undefined): value is T {
  return value !== null && value !== undefined
}
