// What the Devices operations take and answer, as the pages name it.
import type {RpcMethods} from "./generated/rpc-types.js"

export type DevicesMethods = RpcMethods

/** A device with its status and the state of its configuration, as `devices.get` answers it. */
export type DeviceDetails = RpcMethods["devices.get"]["result"]
/** A device, as the list and the detail show it. */
export type Device = DeviceDetails["device"]
/** What became of the newest version of a device's configuration. */
export type DeviceConfiguration = NonNullable<DeviceDetails["configuration"]>
/** The filter and the page of `devices.list`. */
export type DeviceFilter = RpcMethods["devices.list"]["params"]
/** A pairing code. */
export type PairingCode = RpcMethods["devices.issueCode"]["result"]
/** A command that was sent to a device. */
export type SentCommand = RpcMethods["devices.commands.list"]["result"]["items"][number]
/** One entry of a device's history. */
export type HistoryEntry = RpcMethods["devices.history"]["result"]["items"][number]
/** A kind the application declares. */
export type DeviceKind = RpcMethods["devices.kinds"]["result"]["kinds"][number]
