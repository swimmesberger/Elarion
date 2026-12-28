// An error state per AppError kind. The generated client throws RpcError (a server answer with a stable code,
// ADR-0080), RpcTransportError, RpcTimeoutError, RpcParamsValidationError, RpcResultValidationError and the decision-cancelled error; this
// file reads them by their contract (the RpcError's `kind`, else its HTTP `status`; the error names), never by class
// identity, so it works with every module's own generated client and with an application's mapError that keeps the
// original as `cause`.
import type {FieldErrors} from "./schema.js"

/** What went wrong, as a page shows it. */
export type ErrorKind =
  | "validation"
  | "not_found"
  | "conflict"
  | "forbidden"
  | "unauthorized"
  | "business_rule"
  | "decision_required"
  | "rate_limited"
  | "internal"
  | "unavailable"
  | "timeout"
  | "network"
  /** Page and server do not fit together: the server does not know the operation, or the page cannot read its answer. */
  | "contract_mismatch"
  | "cancelled"

/** A classified error: its kind, its stable code, the server's message, and what a form needs from it. */
export interface ErrorView {
  readonly kind: ErrorKind
  /** The stable code (`"not_found"`, `"invoice.already_sent"`); for a client-side failure, the kind. */
  readonly code: string
  readonly message: string
  /** The typed payload the method declares for the code; undefined when none. */
  readonly data: unknown
  /** The support reference of an unexpected server error. */
  readonly reference: string | undefined
  /** Validation messages by field path, in the server's notation. */
  readonly fieldErrors: FieldErrors
  /** Validation messages that belong to no field. */
  readonly formErrors: readonly string[]
  /**
   * Whether to offer the person to send the same call again: it can succeed, and it repeats nothing that was carried out. A
   * query client that repeats calls by itself asks the generated `isRetryable`, which leaves out a `contract_mismatch`.
   */
  readonly retryable: boolean
  /** The error as thrown. */
  readonly cause: unknown
}

// The kinds a generated RpcError reports (its `kind`): the AppError kinds the server answers with.
const SERVER_KINDS: ReadonlySet<string> = new Set<ErrorKind>([
  "validation",
  "not_found",
  "conflict",
  "forbidden",
  "unauthorized",
  "business_rule",
  "decision_required",
  "rate_limited",
  "internal",
])

// The kind of an HTTP status, for an RpcError without a kind the classifier knows: the server's HttpAppErrorMapper
// read backwards. 409 answers a decision too, which only the error's `kind` tells.
const KIND_BY_STATUS: Readonly<Record<number, ErrorKind>> = {
  400: "validation",
  401: "unauthorized",
  403: "forbidden",
  404: "not_found",
  409: "conflict",
  422: "business_rule",
  429: "rate_limited",
}

// The codes a retry can clear (the generated isRetryable).
const RETRYABLE_CODES: ReadonlySet<string> = new Set(["internal", "idempotency.in_progress", "concurrency.contended", "concurrency.locked"])

// The code of a name the operation wire does not serve.
const OPERATION_NOT_FOUND = "operation.not_found"

interface RpcErrorLike {
  readonly kind?: unknown
  readonly status?: unknown
  readonly code: string
  readonly data?: unknown
  readonly reference?: string
  readonly message: string
}

/** Whether `value` is a classified error. */
export function isErrorView(value: unknown): value is ErrorView {
  return typeof value === "object" && value !== null && "kind" in value && "fieldErrors" in value && "retryable" in value
}

/** Classifies whatever a call threw; a classified error, such as a command's, is the answer itself. */
export function classifyError(error: unknown): ErrorView {
  if (isErrorView(error)) return error
  for (let current: unknown = error, depth = 0; current !== undefined && current !== null && depth < 8; depth++) {
    const view = classifyOne(current, error)
    if (view !== undefined) return view
    current = current instanceof Error ? current.cause : undefined
  }
  const message = error instanceof Error ? error.message : String(error)
  return view("internal", "internal", message, error, {retryable: false})
}

function classifyOne(current: unknown, original: unknown): ErrorView | undefined {
  if (isRpcError(current)) {
    const status = typeof current.status === "number" ? current.status : undefined
    // A 503 is the service being away (maintenance, a restart), with or without a problem details body.
    if (status === 503) return view("unavailable", "unavailable", current.message, original, {retryable: true})
    // Not a thing that is gone, although it is a 404. Another node may know the operation while a deployment rolls.
    if (current.code === OPERATION_NOT_FOUND) {
      return view("contract_mismatch", current.code, current.message, original, {retryable: true})
    }
    const kind = typeof current.kind === "string" && SERVER_KINDS.has(current.kind)
      ? current.kind as ErrorKind
      : (status !== undefined ? KIND_BY_STATUS[status] : undefined) ?? "internal"
    const validation = kind === "validation" ? readValidation(current.data) : undefined
    return view(kind, current.code, current.message, original, {
      data: current.data,
      reference: current.reference,
      fieldErrors: validation?.fieldErrors,
      formErrors: validation?.formErrors,
      retryable: RETRYABLE_CODES.has(current.code) || (status !== undefined && isRetryableStatus(status)),
    })
  }
  if (!(current instanceof Error)) return undefined
  switch (current.name) {
    case "RpcParamsValidationError": {
      const fieldErrors = (current as Error & { fieldErrors?: FieldErrors }).fieldErrors ?? {}
      const {[""]: own, ...members} = fieldErrors
      return view("validation", "validation", current.message, original, {
        fieldErrors: members,
        formErrors: own ?? [],
        retryable: false,
      })
    }
    case "RpcResultValidationError":
      // The call succeeded: a query may be sent again, a command was carried out.
      return view("contract_mismatch", "contract_mismatch", current.message, original, {
        retryable: (current as Error & { readOnly?: boolean }).readOnly === true,
      })
    case "RpcTransportError": {
      const status = (current as Error & { status?: number }).status ?? 0
      if (status === 503) return view("unavailable", "unavailable", current.message, original, {retryable: true})
      if (status === 401) return view("unauthorized", "unauthorized", current.message, original, {retryable: false})
      if (status === 403) return view("forbidden", "forbidden", current.message, original, {retryable: false})
      if (status === 404) return view("not_found", "not_found", current.message, original, {retryable: false})
      return view("internal", "internal", current.message, original, {retryable: isRetryableStatus(status)})
    }
    case "RpcTimeoutError":
      return view("timeout", "timeout", current.message, original, {retryable: true})
    case "RpcDecisionCancelledError":
    case "AbortError":
      return view("cancelled", "cancelled", current.message, original, {retryable: false})
    default:
      if (current instanceof TypeError && /fetch|network|load failed/i.test(current.message)) {
        return view("network", "network", current.message, original, {retryable: true})
      }
      return undefined
  }
}

function view(
  kind: ErrorKind,
  code: string,
  message: string,
  cause: unknown,
  parts: {
    data?: unknown
    reference?: string | undefined
    fieldErrors?: FieldErrors | undefined
    formErrors?: readonly string[] | undefined
    retryable: boolean
  }
): ErrorView {
  return {
    kind,
    code,
    message,
    data: parts.data,
    reference: parts.reference,
    fieldErrors: parts.fieldErrors ?? {},
    formErrors: parts.formErrors ?? [],
    retryable: parts.retryable,
    cause,
  }
}

// The generated RpcError: a stable string code, and the kind and HTTP status of the server's answer.
function isRpcError(value: unknown): value is RpcErrorLike {
  const candidate = value as Partial<RpcErrorLike>
  return (
    value instanceof Error &&
    typeof candidate.code === "string" &&
    (typeof candidate.kind === "string" || typeof candidate.status === "number")
  )
}

// The statuses a retry can clear (the generated isRetryable): a timeout, a rate limit, a server or gateway failure.
function isRetryableStatus(status: number): boolean {
  return status === 408 || status === 429 || status >= 500
}

// The payload of a validation error (ValidationErrorData): `errors` for the whole request, `fieldErrors` by path.
function readValidation(data: unknown): { fieldErrors: FieldErrors; formErrors: readonly string[] } {
  if (typeof data !== "object" || data === null) return {fieldErrors: {}, formErrors: []}
  const record = data as { errors?: unknown; fieldErrors?: unknown }
  const fieldErrors: Record<string, string[]> = {}
  const formErrors: string[] = []
  if (typeof record.fieldErrors === "object" && record.fieldErrors !== null) {
    for (const [path, messages] of Object.entries(record.fieldErrors as Record<string, unknown>)) {
      const list = Array.isArray(messages) ? messages.map(String) : [String(messages)]
      if (path === "") {
        formErrors.push(...list)
      } else {
        fieldErrors[path] = list
      }
    }
  }
  if (Array.isArray(record.errors)) {
    // The flat list repeats the field messages; keep only the ones no field carries.
    const onFields = new Set(Object.values(fieldErrors).flat())
    for (const message of record.errors.map(String)) {
      if (!onFields.has(message) && !formErrors.includes(message)) formErrors.push(message)
    }
  }
  return {fieldErrors, formErrors}
}

/** True when `error` is the server's answer that a previewed outcome changed before its commit (ADR-0104). */
export function isPreviewChanged(error: unknown): boolean {
  const classified = classifyError(error)
  return classified.kind === "conflict" && classified.code === "preview.changed"
}
