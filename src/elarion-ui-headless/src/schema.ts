// Client validation and required marks from the generated request schema. The generated Zod schemas implement
// Standard Schema (https://standardschema.dev), so validation goes through its one `validate` function and the
// package depends on no schema library; validation.ts words what a Zod schema reports. Paths use the server's notation of ValidationErrorData.fieldErrors
// ("address.street", "items[1].name"; "" for the params object itself), so a client failure and a server
// validation error land on the same field.
import type {Labels} from "./labels.js"
import {isWordedSchema, wordedIssues} from "./validation.js"
import type {LabelledSchema} from "./value-field.js"

/** The part of the Standard Schema interface this package reads. */
export interface StandardSchemaLike {
  readonly "~standard": {
    readonly validate: (value: unknown) => StandardResult | Promise<StandardResult>
  }
}

/** The result of a Standard Schema validation. */
export type StandardResult =
  | { readonly value: unknown; readonly issues?: undefined }
  | { readonly issues: readonly StandardIssue[] }

/** One issue of a Standard Schema validation. */
export interface StandardIssue {
  readonly message: string
  readonly path?: readonly (PropertyKey | { readonly key: PropertyKey })[] | undefined
}

/** Messages by field path, in the server's notation. */
export type FieldErrors = Readonly<Record<string, readonly string[]>>

/** Formats a path in the server's notation: members joined with ".", indexes as "[i]". */
export function formatPath(path: readonly (PropertyKey | { readonly key: PropertyKey })[] | undefined): string {
  let key = ""
  for (const raw of path ?? []) {
    const segment = typeof raw === "object" && raw !== null ? raw.key : raw
    if (typeof segment === "number") {
      key += `[${segment}]`
    } else {
      key += key === "" ? String(segment) : `.${String(segment)}`
    }
  }
  return key
}

/** Groups issues by field path. */
export function issuesToFieldErrors(issues: readonly StandardIssue[]): FieldErrors {
  const errors = new Map<string, string[]>()
  for (const issue of issues) {
    const key = formatPath(issue.path)
    const messages = errors.get(key)
    if (messages === undefined) {
      errors.set(key, [issue.message])
    } else {
      messages.push(issue.message)
    }
  }
  return Object.fromEntries(errors)
}

/**
 * Validates `value` against `schema`: no errors is `{}`. With `labels`, the messages of a generated schema are the texts
 * under `elarion.validation.`; without, and for a schema of another library, they are the schema's own.
 */
export async function validateWithSchema(schema: StandardSchemaLike, value: unknown, labels?: Labels): Promise<FieldErrors> {
  if (labels !== undefined && isLabelledSchema(schema)) return schema.validateWith(value, labels)
  if (labels !== undefined && isWordedSchema(schema)) return issuesToFieldErrors(await wordedIssues(schema, value, labels))
  const result = await schema["~standard"].validate(value)
  return result.issues === undefined ? {} : issuesToFieldErrors(result.issues)
}

function isLabelledSchema(schema: StandardSchemaLike): schema is LabelledSchema {
  return typeof (schema as Partial<LabelledSchema>).validateWith === "function"
}

// What requiredness reads of a schema: Zod (3 and 4) objects expose their members as `shape`, and every schema
// answers `safeParse`. A schema without them has no member the package can mark.
interface ShapedSchema {
  readonly shape?: Readonly<Record<string, unknown>> | (() => Readonly<Record<string, unknown>>)
}

/** A schema that answers `safeParse`, as Zod's do. */
export interface ParsingSchema {
  safeParse(value: unknown): { readonly success: boolean }
}

/**
 * The members of a request schema that are required, by path: a member is required when its schema accepts
 * neither a missing value nor `null` (ADR-0082: requiredness comes from nullability). Nested objects are
 * followed, so `address.street` is listed when `address` and `street` are both required.
 */
export function requiredMembers(schema: unknown): ReadonlySet<string> {
  const required = new Set<string>()
  collectRequired(schema, "", required, 0)
  return required
}

function collectRequired(schema: unknown, prefix: string, required: Set<string>, depth: number): void {
  const shape = shapeOf(schema)
  if (shape === undefined || depth > 8) return
  for (const [name, member] of Object.entries(shape)) {
    const path = prefix === "" ? name : `${prefix}.${name}`
    if (!isParsing(member)) continue
    const acceptsMissing = member.safeParse(undefined).success
    const acceptsNull = member.safeParse(null).success
    if (!acceptsMissing && !acceptsNull) {
      required.add(path)
      collectRequired(member, path, required, depth + 1)
    }
  }
}

function shapeOf(schema: unknown): Readonly<Record<string, unknown>> | undefined {
  if (typeof schema !== "object" || schema === null) return undefined
  const shape = (schema as ShapedSchema).shape
  const resolved = typeof shape === "function" ? shape() : shape
  return typeof resolved === "object" && resolved !== null ? resolved : undefined
}

function isParsing(value: unknown): value is ParsingSchema {
  return typeof value === "object" && value !== null && typeof (value as ParsingSchema).safeParse === "function"
}

/**
 * The schema of the member at `path` (`dueDate`, `address.street`) of an object schema, as far as it answers
 * `safeParse`; undefined when the schema has no such member or exposes no shape. Optional and nullable wrappers on
 * the way are looked through.
 */
export function memberSchema(schema: unknown, path: string): ParsingSchema | undefined {
  let current: unknown = schema
  for (const segment of parsePath(path)) {
    if (typeof segment === "number") return undefined
    const shape = shapeOf(unwrap(current))
    current = shape?.[segment]
    if (current === undefined) return undefined
  }
  return isParsing(current) ? current : undefined
}

// Zod's optional, nullable and default wrappers hold the inner schema; the shape is read from it.
function unwrap(schema: unknown): unknown {
  let current = schema
  for (let depth = 0; depth < 4 && shapeOf(current) === undefined; depth++) {
    const inner = (current as { unwrap?: () => unknown } | null | undefined)?.unwrap
    if (typeof inner !== "function") break
    current = inner.call(current)
  }
  return current
}

/** Reads the value at a path in the server's notation (`a.b`, `items[1].name`). */
export function getPath(source: unknown, path: string): unknown {
  let value = source
  for (const segment of parsePath(path)) {
    if (typeof value !== "object" || value === null) return undefined
    value = (value as Record<PropertyKey, unknown>)[segment]
  }
  return value
}

/** A copy of `source` with `value` at `path`; objects and arrays on the way are copied, never mutated. */
export function setPath<T>(source: T, path: string, value: unknown): T {
  const segments = parsePath(path)
  if (segments.length === 0) return value as T
  const write = (node: unknown, index: number): unknown => {
    const segment = segments[index]
    const copy: Record<PropertyKey, unknown> | unknown[] = Array.isArray(node)
      ? [...node]
      : typeof node === "object" && node !== null
        ? {...(node as Record<PropertyKey, unknown>)}
        : typeof segment === "number" ? [] : {}
    const current = (copy as Record<PropertyKey, unknown>)[segment]
    ;(copy as Record<PropertyKey, unknown>)[segment] = index === segments.length - 1 ? value : write(current, index + 1)
    return copy
  }
  return write(source, 0) as T
}

/** The segments of a path in the server's notation: names as strings, indexes as numbers. */
export function parsePath(path: string): (string | number)[] {
  const segments: (string | number)[] = []
  for (const match of path.matchAll(/([^.[\]]+)|\[(\d+)\]/g)) {
    if (match[2] !== undefined) {
      segments.push(Number(match[2]))
    } else if (match[1] !== undefined) {
      segments.push(match[1])
    }
  }
  return segments
}
