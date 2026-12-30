import type {RpcMethods} from "./generated/rpc-types.js"

export type AgentList = RpcMethods["independentAgents.list"]["result"]
export type Agent = AgentList["agents"][number]
export type Limits = AgentList["limits"]
export type HeardOccasion = Agent["occasions"][number]
export type Occasion = RpcMethods["independentAgents.occasions.list"]["result"]["occasions"][number]
export type Purpose = RpcMethods["independentAgents.update"]["params"]
export type UpdatedAgent = RpcMethods["independentAgents.update"]["result"]
export type TaskFilter = Pick<RpcMethods["independentAgents.tasks.list"]["params"], "serviceAccountId" | "state" | "effect" | "key" | "givenFrom" | "givenBefore">
export type Task = RpcMethods["independentAgents.tasks.list"]["result"]["items"][number]
export type TaskView = RpcMethods["independentAgents.tasks.get"]["result"]
export type TaskCall = TaskView["calls"][number]
