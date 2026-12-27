// What the page knows about a device kind: what the application declared on the server (`devices.kinds`), and what its
// modules contribute here, at the module's one extension point.
import type {ComponentType} from "react"
import {useQuery} from "@tanstack/react-query"
import {defineExtensionPoint} from "@swimmesberger/elarion-contributions"
import {useContributions} from "@swimmesberger/elarion-contributions/react"
import {useCanCall, useLabels} from "@swimmesberger/elarion-ui-headless/react"
import {useDevicesClient} from "./generated/module-client.js"
import type {Device, DeviceConfiguration, DeviceKind, PairingCode} from "./types.js"

/** What a kind's panel gets. It is rendered again when the device reports or changes. */
export interface DevicePanelProps {
  readonly device: Device
  /** The newest status the device reported, as the application's type of the kind writes it; undefined before the first. */
  readonly status: unknown
  /** When it was reported. */
  readonly statusReportedAt: string | undefined
  /** What became of the newest version of its configuration; undefined for a kind without one. */
  readonly configuration: DeviceConfiguration | undefined
}

/** What an application adds for one device kind. */
export interface DeviceKindContribution {
  /** The kind, as `[DeviceKind]` names it. */
  readonly kind: string
  /** What people call the kind: a label key, or the text itself. */
  readonly label?: string
  /** On the page of a device of this kind, in the place of the status as it was reported. */
  readonly panel?: ComponentType<DevicePanelProps>
  /**
   * What the QR code of a pairing code holds, such as the address of the device's setup page with the code in it. The code
   * itself when omitted.
   */
  readonly pairingText?: (code: PairingCode) => string
}

/** Where an application adds what it knows about a device kind: a contribution shows for its kind alone. */
export const deviceKinds = defineExtensionPoint<DeviceKindContribution>("devices.kinds")

/** What the application contributes for `kind`, in order. */
export function useKindContributions(kind: string) {
  return useContributions(deviceKinds).filter((contribution) => contribution.kind === kind)
}

/** What people call a kind: the label of its contribution, the name the application declared otherwise. */
export function useKindName(): (kind: string) => string {
  const labels = useLabels()
  const contributions = useContributions(deviceKinds)
  return (kind) => {
    const label = contributions.find((contribution) => contribution.kind === kind && contribution.label !== undefined)?.label
    return label === undefined ? kind : labels.t(label)
  }
}

/** The kinds the application declares; none for a caller who may not read them. They change with a deployment only. */
export function useDeclaredKinds(): readonly DeviceKind[] {
  const client = useDevicesClient()
  const query = useQuery({
    queryKey: ["devices.kinds", {}],
    queryFn: ({signal}) => client.call("devices.kinds", {}, {signal}),
    enabled: useCanCall(client, "devices.kinds").allowed,
    staleTime: Infinity,
  })
  return query.data?.kinds ?? []
}
