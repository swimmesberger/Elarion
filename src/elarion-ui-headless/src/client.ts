// The binding between the headless state and one generated client. The package never imports generated code:
// an application (or a packaged module, for its own client) hands over the generated values once, and every list,
// command and gate reads them from here. Every member but `call` is optional, because the generator emits a block
// only when the schema has an entry for it.
import type {StandardSchemaLike} from "./schema.js"

/** The shape every method of a generated `RpcMethods` has: its params and its result. */
export interface MethodShape {
  readonly params: unknown
  readonly result: unknown
}

/** A method map: the generated `RpcMethods` interface satisfies it. */
export type MethodMap<M> = { readonly [K in keyof M]: MethodShape }

/** A method name of a method map. */
export type MethodName<M> = keyof M & string

/** The params of a method. An indexed access, like the generated `RpcParams`, so the generated `call` fits. */
export type ParamsOf<M extends MethodMap<M>, K extends keyof M> = M[K]["params"]

/** The result of a method. */
export type ResultOf<M extends MethodMap<M>, K extends keyof M> = M[K]["result"]

/** Per-call options the headless state passes to `call`; the generated `RpcRequestOptions` accepts them. */
export interface CallOptions {
  readonly signal?: AbortSignal
}

/** One allowed sort key of a list method, as the generated `rpcSortKeys` lists it. */
export interface SortKeyInfo {
  readonly key: string
  readonly direction: "ascending" | "descending"
  readonly default?: boolean
}

/**
 * A method's client-visible requirements, as the generated `rpcMethodInfo` lists them; `canCall` from
 * `@swimmesberger/elarion-contributions` decides them.
 */
export interface MethodInfoLike {
  readonly readOnly?: boolean
  readonly requires?: {
    readonly anonymous?: boolean
    readonly authenticated?: boolean
    readonly permissions?: readonly string[]
    readonly anyOfPermissions?: readonly (readonly string[])[]
    readonly roles?: readonly string[]
    readonly memberPermissions?: readonly {
      readonly member: readonly string[]
      readonly permissions: Readonly<Record<string, string>>
      readonly anyOf?: readonly string[]
    }[]
    readonly serverChecks?: boolean
  }
}

/** A decision the server asks before it runs a call, as the generated `decisionQuestion` returns it. */
export interface DecisionQuestionLike {
  readonly code: string
  readonly message: string
  readonly options: readonly string[]
  readonly perItem: boolean
  readonly data: unknown
}

/**
 * Everything the headless state needs from one generated client. Pass the generated values as they are:
 *
 * ```ts
 * import { createRpcClient, decisionQuestion, queriesInvalidatedBy, rpcMethodInfo } from "./generated/rpc-client"
 * import { rpcLimits, rpcParamsSchemas, rpcPresets, rpcSortKeys, rpcMaxSortLevels } from "./generated/rpc-schemas"
 * import type { RpcMethods } from "./generated/rpc-types"
 *
 * export const billing = defineElarionClient<RpcMethods>({
 *   // The url defaults to the prefix the schema was exported with; pass one for a proxy that adds a path.
 *   call: createRpcClient().call,
 *   methodInfo: rpcMethodInfo, paramsSchemas: rpcParamsSchemas, invalidatedBy: queriesInvalidatedBy,
 *   sortKeys: rpcSortKeys, maxSortLevels: rpcMaxSortLevels, presets: rpcPresets, limits: rpcLimits,
 *   decisionQuestion,
 * })
 * ```
 */
export interface ElarionClient<M extends MethodMap<M>> {
  /** Sends one call: the generated client's `call`, or an application seam of the same shape. */
  readonly call: <K extends MethodName<M>>(method: K, params: ParamsOf<M, K>, options?: CallOptions) => Promise<ResultOf<M, K>>
  /** The generated `rpcMethodInfo`: what each method requires, for `canCall`. */
  readonly methodInfo?: { readonly [K in MethodName<M>]?: MethodInfoLike }
  /** The generated `rpcParamsSchemas`: the request schemas, for client validation and required marks. */
  readonly paramsSchemas?: { readonly [K in MethodName<M>]?: StandardSchemaLike | unknown }
  /** The generated `queriesInvalidatedBy`: the queries a successful call makes stale. */
  readonly invalidatedBy?: (method: MethodName<M>) => readonly string[]
  /** The generated `rpcSortKeys`. */
  readonly sortKeys?: { readonly [method: string]: readonly SortKeyInfo[] | undefined }
  /** The generated `rpcMaxSortLevels`. */
  readonly maxSortLevels?: { readonly [method: string]: number | undefined }
  /** The generated `rpcPresets`. */
  readonly presets?: { readonly [method: string]: { readonly [name: string]: unknown } | undefined }
  /** The generated `rpcLimits`: a list's `size` limits bound its page size. */
  readonly limits?: { readonly [method: string]: unknown }
  /** The generated `decisionQuestion`, emitted when a method declares a decision. */
  readonly decisionQuestion?: (method: never, error: unknown) => DecisionQuestionLike | undefined
}

/** Binds a generated client; an identity function that only checks and keeps the types. */
export function defineElarionClient<M extends MethodMap<M>>(client: ElarionClient<M>): ElarionClient<M> {
  return client
}

/** The request schema of `method`, when the client has one that validates (a Standard Schema). */
export function paramsSchemaOf<M extends MethodMap<M>>(
  client: ElarionClient<M>,
  method: MethodName<M>
): StandardSchemaLike | undefined {
  const schema = (client.paramsSchemas as Readonly<Record<string, unknown>> | undefined)?.[method]
  return isStandardSchema(schema) ? schema : undefined
}

function isStandardSchema(value: unknown): value is StandardSchemaLike {
  return (
    (typeof value === "object" || typeof value === "function") &&
    value !== null &&
    typeof (value as { "~standard"?: { validate?: unknown } })["~standard"]?.validate === "function"
  )
}
