// The field of a value whose type a page learns only when it runs: a setting, or the value of a workflow's signal. The
// server describes it (Elarion.Fields.ValueField), and this file makes of the description what a command form needs, a schema
// with required marks and messages, and what a page shows, the value and its limits in words. The server checks every value
// again, so a rule this file does not know, such as a pattern in .NET's dialect, is the server's to refuse.
import {createLabels, type Labels} from "./labels.js"
import {parseTimeSpan, timeSpanSeconds} from "./duration.js"
import {issuesToFieldErrors, type FieldErrors, type ParsingSchema, type StandardIssue, type StandardSchemaLike} from "./schema.js"

/** What a form asks for to get a value. */
export type ValueFieldKind =
  | "Text" | "Integer" | "Decimal" | "Boolean" | "Choice" | "Date" | "Time" | "DateTime" | "Duration" | "Record" | "Json"

/** The kind of a value and the limits its declaration states. */
export interface ValueShape {
  readonly kind: ValueFieldKind
  /** Whether a value must be given. */
  readonly isRequired?: boolean
  /** The smallest and the largest value, as text in the form the value has in JSON. */
  readonly minimum?: string | null
  readonly maximum?: string | null
  readonly minimumIsExclusive?: boolean
  readonly maximumIsExclusive?: boolean
  readonly minLength?: number | null
  readonly maxLength?: number | null
  readonly maxDecimalPlaces?: number | null
  /** The regular expression a text must match, in .NET's dialect; the server checks it. */
  readonly pattern?: string | null
  /** The values of the kind `Choice`. */
  readonly choices?: readonly ValueChoice[] | null
}

/** One value to choose. */
export interface ValueChoice {
  readonly value?: unknown
  readonly name: string
}

/** One member of a record. */
export interface ValueFieldMember extends ValueShape {
  readonly name: string
  readonly description?: string | null
}

/** The field of a value; a record has its members, one level deep. */
export interface ValueField extends ValueShape {
  readonly members?: readonly ValueFieldMember[] | null
}

/**
 * The value as the server takes it: an empty control is `null`, and so is a record of which nothing was filled in when it may
 * be left out. A record's member without a value is left out, so its declared default holds.
 */
export function valueToSend(field: ValueField, value: unknown): unknown {
  if (value === undefined) return null
  if (field.kind !== "Record" || field.isRequired === true || typeof value !== "object" || value === null) return value
  return Object.values(value).some((member) => member !== undefined) ? value : null
}

/**
 * The schema of a request whose member `name` is the value of `field`, for {@link createForm}: it marks what is required and
 * words its messages with the shell's labels.
 */
export function valueFieldSchema(name: string, field: ValueField): StandardSchemaLike {
  const check = (request: unknown, labels: Labels): readonly StandardIssue[] => {
    const value = valueToSend(field, (request as Readonly<Record<string, unknown>> | undefined)?.[name])
    return issuesOf(field, value, labels).map((issue) => ({...issue, path: [name, ...(issue.path ?? [])]}))
  }
  const schema: LabelledSchema & { readonly shape: Readonly<Record<string, unknown>> } = {
    "~standard": {
      validate: (request) => {
        const issues = check(request, createLabels({locale: "en"}))
        return issues.length === 0 ? {value: request} : {issues}
      },
    },
    shape: {[name]: partOf(field)},
    validateWith: (request, labels) => issuesToFieldErrors(check(request, labels)),
  }
  return schema
}

/** A schema that words its messages itself, with the labels it is given. */
export interface LabelledSchema extends StandardSchemaLike {
  validateWith(value: unknown, labels: Labels): FieldErrors
}

// What requiredMembers reads: whether the part takes no value, and a record's members.
function partOf(field: ValueField): ParsingSchema & { readonly shape?: Readonly<Record<string, unknown>> } {
  return {
    safeParse: (value) => ({success: field.isRequired !== true || (value !== undefined && value !== null)}),
    ...(field.kind === "Record" ? {shape: Object.fromEntries((field.members ?? []).map((member) => [member.name, partOf(member)]))} : {}),
  }
}

function issuesOf(field: ValueField, value: unknown, labels: Labels): readonly StandardIssue[] {
  if (value === undefined || value === null || (value === "" && (field.minLength ?? 0) > 0)) {
    return field.isRequired === true ? [{message: labels.t("elarion.validation.required")}] : []
  }
  if (field.kind === "Record" && typeof value === "object") {
    return (field.members ?? []).flatMap((member) =>
      issuesOf(member, (value as Readonly<Record<string, unknown>>)[member.name], labels)
        .map((issue) => ({...issue, path: [member.name]})))
  }
  const message = refusalOf(field, value, labels)
  return message === undefined ? [] : [{message}]
}

function refusalOf(field: ValueShape, value: unknown, labels: Labels): string | undefined {
  const text = (key: string, params?: Readonly<Record<string, string>>) => labels.t(`elarion.validation.${key}`, params)
  if (field.kind === "Choice") return field.choices?.some((choice) => same(choice.value, value)) === false ? text("choice") : undefined
  if (field.kind === "Integer" && !Number.isInteger(value)) return text("whole-number")
  if (field.kind === "Text" && typeof value === "string") {
    if (present(field.minLength) && value.length < field.minLength) return text("too-short", {min: labels.formatNumber(field.minLength)})
    if (present(field.maxLength) && value.length > field.maxLength) return text("too-long", {max: labels.formatNumber(field.maxLength)})
  }
  const places = field.maxDecimalPlaces
  if (field.kind === "Decimal" && present(places) && typeof value === "number" && Number(value.toFixed(places)) !== value) {
    return text("step", {step: labels.formatNumber(10 ** -places, {maximumFractionDigits: 20})})
  }

  const calendar = field.kind === "Date" || field.kind === "DateTime"
  const minimum = compare(field.kind, value, field.minimum)
  if (minimum !== undefined && (minimum < 0 || (minimum === 0 && field.minimumIsExclusive === true))) {
    const min = limitText(field.kind, field.minimum!, labels)
    return calendar ? labels.t("elarion.date.before-min", {min}) : text(field.minimumIsExclusive === true ? "not-above" : "too-small", {min})
  }
  const maximum = compare(field.kind, value, field.maximum)
  if (maximum !== undefined && (maximum > 0 || (maximum === 0 && field.maximumIsExclusive === true))) {
    const max = limitText(field.kind, field.maximum!, labels)
    return calendar ? labels.t("elarion.date.after-max", {max}) : text(field.maximumIsExclusive === true ? "not-below" : "too-large", {max})
  }
  return undefined
}

// Below zero when the value lies under the limit; undefined when one of them is no value of the kind.
function compare(kind: ValueFieldKind, value: unknown, limit: string | null | undefined): number | undefined {
  if (!present(limit)) return undefined
  const order = kind === "Integer" || kind === "Decimal" ? Number
    : kind === "Date" || kind === "DateTime" ? (text: unknown) => Date.parse(String(text))
      : kind === "Time" || kind === "Duration" ? (text: unknown) => timeSpanSeconds(parseTimeSpan(String(text)) ?? "") ?? Number.NaN
        : undefined
  const difference = order === undefined ? Number.NaN : order(value) - order(limit)
  return Number.isNaN(difference) ? undefined : difference
}

function limitText(kind: ValueFieldKind, limit: string, labels: Labels): string {
  return typeOfNumber(kind) ? labels.formatNumber(Number(limit), {maximumFractionDigits: 20}) : formatSingle(kind, limit, labels)
}

// The ends of the number types, which people write into [Range] for "no limit".
const NO_LIMIT: ReadonlySet<string> = new Set(["2147483647", "-2147483648", "9223372036854775807", "-9223372036854775808", "1.7976931348623157E+308", "-1.7976931348623157E+308"])

/** The limits of a value in words, as a hint beside its control; `undefined` when there is nothing to say. */
export function valueLimits(field: ValueShape, labels: Labels): string | undefined {
  const text = (key: string, params: Readonly<Record<string, string>>) => labels.t(`elarion.value.${key}`, params)
  const limit = (value: string | null | undefined) =>
    present(value) && !NO_LIMIT.has(value) ? limitText(field.kind, value, labels) : undefined
  const min = limit(field.minimum)
  const max = limit(field.maximum)
  const parts: string[] = []
  if (min !== undefined && max !== undefined && field.minimumIsExclusive !== true && field.maximumIsExclusive !== true) parts.push(text("between", {min, max}))
  else {
    if (min !== undefined) parts.push(text(field.minimumIsExclusive === true ? "above" : "min", {min}))
    if (max !== undefined) parts.push(text(field.maximumIsExclusive === true ? "below" : "max", {max}))
  }
  if (present(field.maxDecimalPlaces)) parts.push(text("decimals", {places: labels.formatNumber(field.maxDecimalPlaces)}))
  if (field.kind === "Text") {
    if ((field.minLength ?? 0) > 1) parts.push(text("min-length", {min: labels.formatNumber(field.minLength!)}))
    if (present(field.maxLength)) parts.push(text("max-length", {max: labels.formatNumber(field.maxLength)}))
  }
  return parts.length === 0 ? undefined : parts.join(" ")
}

/** A value of the field as a page shows it; `choice` gives the text of a chosen value. */
export function formatValue(field: ValueField, value: unknown, labels: Labels, choice: (choice: ValueChoice) => string = ({name}) => name): string {
  if (value === undefined || value === null) return labels.t("elarion.value.unset")
  const chosen = field.kind === "Choice" ? field.choices?.find((candidate) => same(candidate.value, value)) : undefined
  return chosen === undefined ? formatSingle(field.kind, value, labels) : choice(chosen)
}

function formatSingle(kind: ValueFieldKind, value: unknown, labels: Labels): string {
  if (typeof value === "boolean") return labels.t(value ? "elarion.value.yes" : "elarion.value.no")
  if (typeof value === "number") return labels.formatNumber(value, {maximumFractionDigits: 20})
  if (typeof value !== "string") return JSON.stringify(value)
  if (kind === "Date" && !Number.isNaN(Date.parse(value))) return labels.formatDate(value)
  if (kind === "DateTime" && !Number.isNaN(Date.parse(value))) return labels.formatDateTime(value)
  return value === "" ? labels.t("elarion.value.empty") : value
}

/** Whether two JSON values are the same. */
function same(left: unknown, right: unknown): boolean {
  return JSON.stringify(left) === JSON.stringify(right)
}

function typeOfNumber(kind: ValueFieldKind): boolean {
  return kind === "Integer" || kind === "Decimal"
}

function present<T>(value: T | null | undefined): value is T {
  return value !== null && value !== undefined
}
