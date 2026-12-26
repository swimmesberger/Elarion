// The messages of client validation. A generated request schema is a Zod 4 schema, whose own texts are for developers
// ("Too small: expected string to have >=1 characters"), so each issue is worded with a label under
// `elarion.validation.` instead. A message the schema sets itself, from the request's validation attribute, wins.
// Structural types only: the package depends on no schema library.
import type {Labels, LabelParams} from "./labels.js"
import type {StandardIssue} from "./schema.js"

/** What the wording reads of a Zod issue. */
interface ValidationIssue {
  readonly code?: string
  readonly input?: unknown
  readonly origin?: string
  readonly minimum?: number | bigint
  readonly maximum?: number | bigint
  readonly inclusive?: boolean
  readonly expected?: string
  readonly format?: string
  readonly divisor?: number | bigint
  readonly params?: Readonly<Record<string, unknown>>
}

/** A Zod 4 schema, as far as wording its issues needs it. */
interface WordedSchema {
  safeParseAsync(value: unknown, context: { readonly error: (issue: ValidationIssue) => string }): Promise<
    | { readonly success: true }
    | { readonly success: false; readonly error: { readonly issues: readonly (StandardIssue & ValidationIssue)[] } }
  >
}

/** Whether `schema` takes the words of its messages from its caller; another library's schema keeps its own. */
export function isWordedSchema(schema: unknown): schema is WordedSchema {
  return typeof schema === "object" && schema !== null && "_zod" in schema
    && typeof (schema as Partial<WordedSchema>).safeParseAsync === "function"
}

/** Validates with the texts of `labels`. */
export async function wordedIssues(schema: WordedSchema, value: unknown, labels: Labels): Promise<readonly StandardIssue[]> {
  const result = await schema.safeParseAsync(value, {error: (issue) => issueMessage(issue, labels)})
  if (result.success) return []
  // The generated upload checks carry the server's English message, which would win; their params say what failed.
  return result.error.issues.map((issue) => ({path: issue.path, message: uploadMessage(issue, labels) ?? issue.message}))
}

function issueMessage(issue: ValidationIssue, labels: Labels): string {
  const text = (key: string, params?: LabelParams) => labels.t(`elarion.validation.${key}`, params)
  if (isMissing(issue)) return text("required")
  const min = () => ({min: formatLimit(issue.minimum, labels)})
  const max = () => ({max: formatLimit(issue.maximum, labels)})
  switch (issue.code) {
    case "too_small":
      if (issue.origin === "string") return text("too-short", min())
      if (isList(issue.origin)) return text("too-few", min())
      if (isNumber(issue.origin)) return text(issue.inclusive === false ? "not-above" : "too-small", min())
      return text("invalid")
    case "too_big":
      if (issue.origin === "string") return text("too-long", max())
      if (isList(issue.origin)) return text("too-many", max())
      if (isNumber(issue.origin)) return text(issue.inclusive === false ? "not-below" : "too-large", max())
      return text("invalid")
    case "invalid_type":
      return text(issue.expected === "int" ? "whole-number" : "invalid")
    case "not_multiple_of":
      return text("step", {step: formatLimit(issue.divisor, labels)})
    case "invalid_format":
      return text(issue.format === "email" || issue.format === "url" ? issue.format : "format")
    case "invalid_value":
      return text("choice")
    default:
      return text("invalid")
  }
}

/** No value, or an empty text or list where the schema wants one that is not. */
function isMissing({input}: ValidationIssue): boolean {
  return input === undefined || input === null || input === "" || (Array.isArray(input) && input.length === 0)
}

function isList(origin: string | undefined): boolean {
  return origin === "array" || origin === "set"
}

function isNumber(origin: string | undefined): boolean {
  return origin === "number" || origin === "int" || origin === "bigint"
}

function formatLimit(limit: number | bigint | undefined, labels: Labels): string {
  // The default of three decimals would show a step of 0.0001 as 0.
  return limit === undefined ? "" : labels.formatNumber(Number(limit), {maximumFractionDigits: 20})
}

function uploadMessage(issue: ValidationIssue, labels: Labels): string | undefined {
  const params = issue.params
  if (params?.code === "upload.too_large" && typeof params.maxBytes === "number") {
    return labels.t("elarion.validation.file-size", {max: formatFileSize(params.maxBytes, labels)})
  }
  const types = params?.code === "upload.content_type" ? params.contentTypes
    : params?.code === "upload.file_extension" ? params.fileExtensions : undefined
  return Array.isArray(types) ? labels.t("elarion.validation.file-type", {types: types.join(", ")}) : undefined
}

/** A limit as people read it: 5 MB for 5,000,000 and for 5 × 1024 × 1024 bytes, whichever way it was meant. */
function formatFileSize(bytes: number, labels: Labels): string {
  const base = bytes % 1000 === 0 ? 1000 : 1024
  const units = ["byte", "kilobyte", "megabyte", "gigabyte", "terabyte"]
  let size = bytes
  let unit = 0
  while (size >= base && unit < units.length - 1) {
    size /= base
    unit++
  }
  return labels.formatNumber(size, {style: "unit", unit: units[unit], maximumFractionDigits: 1})
}
