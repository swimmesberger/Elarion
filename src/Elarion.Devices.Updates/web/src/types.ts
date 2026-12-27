// What the DeviceUpdates operations answer, as the pages name it.
import type {RpcMethods} from "./generated/rpc-types.js"

/** A release of device software. */
export type Release = RpcMethods["deviceUpdates.releases.list"]["result"]["items"][number]
/** A rollout with its progress. */
export type Rollout = RpcMethods["deviceUpdates.rollouts.list"]["result"]["items"][number]
/** A device whose update failed. */
export type Failure = RpcMethods["deviceUpdates.rollouts.failures"]["result"]["items"][number]
/** How a release goes to the devices. */
export type RolloutOptions = NonNullable<RpcMethods["deviceUpdates.rollouts.start"]["params"]["options"]>
