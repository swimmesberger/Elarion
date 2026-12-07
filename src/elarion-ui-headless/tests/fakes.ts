// Errors shaped like the ones the generated client throws: the package reads them by their wire contract, so these
// stand in for any module's generated classes.
export class RpcError extends Error {
  readonly rpcCode: number
  readonly code: string
  readonly data: unknown
  readonly reference: string | undefined

  constructor(rpcCode: number, code: string, message: string, data?: unknown, reference?: string) {
    super(message)
    this.name = "RpcError"
    this.rpcCode = rpcCode
    this.code = code
    this.data = data
    this.reference = reference
  }

  get isDecisionRequired() {
    return this.rpcCode === -32006
  }
}

export class RpcTransportError extends Error {
  readonly status: number

  constructor(status: number) {
    super(`RPC transport error: ${status}`)
    this.name = "RpcTransportError"
    this.status = status
  }
}

export function validationError(fieldErrors: Record<string, string[]>): RpcError {
  return new RpcError(-32602, "validation", "Validation failed.", {
    errors: Object.values(fieldErrors).flat(),
    fieldErrors,
  })
}

export function decisionError(code: string, message: string, data?: unknown): RpcError {
  return new RpcError(-32006, code, message, data)
}

/** A capability reader that grants the listed permissions. */
export function caps(permissions: readonly string[] = [], authenticated = true) {
  return {
    user: {isAuthenticated: authenticated},
    isModuleEnabled: () => true,
    hasPermission: (permission: string) => permissions.includes(permission),
    hasRole: () => false,
    isFlagEnabled: () => true,
  }
}
