// The rows and the filter of the Workflows operations, as the pages name them.
import type {RpcMethods} from "./generated/rpc-types.js"

export type WorkflowsMethods = RpcMethods

/** What `workflows.list` answers. */
export type WorkflowList = RpcMethods["workflows.list"]["result"]
/** A workflow of the build, or a name that only stored runs have. */
export type Workflow = WorkflowList["workflows"][number]
export type WorkflowSignal = Workflow["signals"][number]
export type WorkflowSchedule = NonNullable<Workflow["schedule"]>

/** A run as the list shows it. */
export type Run = RpcMethods["workflows.runs.list"]["result"]["items"][number]
export type RunState = Run["state"]
/** The filter of `workflows.runs.list` and of the changes of many runs. */
export type RunFilter = NonNullable<RpcMethods["workflows.runs.list"]["params"]["filter"]>

/** What `workflows.runs.get` answers. */
export type RunDetails = RpcMethods["workflows.runs.get"]["result"]
export type RunStep = RunDetails["steps"][number]
export type RunError = NonNullable<Run["error"]>

/** What a repair did, or would do. */
export type Repair = RpcMethods["workflows.runs.retry"]["result"]
