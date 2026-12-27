// Errors shaped like the ones the generated client throws: the package reads them by their contract, so these
// stand in for any module's generated classes.
export type Kind =
  | "validation"
  | "not_found"
  | "conflict"
  | "forbidden"
  | "unauthorized"
  | "business_rule"
  | "decision_required"
  | "rate_limited"
  | "internal"

// The HTTP status the server answers each kind with (HttpAppErrorMapper).
const STATUS_BY_KIND: Readonly<Record<Kind, number>> = {
  validation: 400,
  unauthorized: 401,
  forbidden: 403,
  not_found: 404,
  conflict: 409,
  decision_required: 409,
  business_rule: 422,
  rate_limited: 429,
  internal: 500,
}

export class RpcError extends Error {
  readonly status: number
  readonly kind: Kind
  readonly code: string
  readonly data: unknown
  readonly reference: string | undefined

  constructor(kind: Kind, code: string, message: string, data?: unknown, reference?: string) {
    super(message)
    this.name = "RpcError"
    this.kind = kind
    this.status = STATUS_BY_KIND[kind]
    this.code = code
    this.data = data
    this.reference = reference
  }

  get isDecisionRequired() {
    return this.kind === "decision_required"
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
  return new RpcError("validation", "validation", "Validation failed.", {
    errors: Object.values(fieldErrors).flat(),
    fieldErrors,
  })
}

export function decisionError(code: string, message: string, data?: unknown): RpcError {
  return new RpcError("decision_required", code, message, data)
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
