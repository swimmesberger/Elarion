import type {JsonSchema} from './schema.js'

export class UnsupportedJsonSchemaError extends Error {
  constructor(
    public readonly schemaPath: string,
    message: string
  ) {
    super(`${schemaPath}: ${message}`)
    this.name = 'UnsupportedJsonSchemaError'
  }
}

export interface SchemaContext {
  root: JsonSchema
  path: string
  resolvingRefs: ReadonlySet<string>
}

export function isNullable(schema: JsonSchema): boolean {
  if (Array.isArray(schema.type)) {
    return schema.type.includes('null')
  }
  if (schema.enum) {
    return schema.enum.includes(null)
  }
  return false
}

/**
 * The value of a node's `const` keyword as a literal, the same text in TypeScript and as the argument of `z.literal`:
 * a string, a number, a Boolean or `null`. A `const` of an object or an array is refused, as no export writes one.
 */
export function constLiteral(schema: JsonSchema, ctx: SchemaContext): string {
  const value: unknown = schema.const
  if (value === null || typeof value === 'string' || typeof value === 'boolean'
    || (typeof value === 'number' && Number.isFinite(value))) {
    return JSON.stringify(value)
  }
  throw new UnsupportedJsonSchemaError(ctx.path, 'const is supported for a string, a number, a boolean or null only')
}

export function baseType(schema: JsonSchema): string | undefined {
  if (Array.isArray(schema.type)) {
    return schema.type.find((type) => type !== 'null')
  }
  return schema.type
}

export function stripNullable(schema: JsonSchema): JsonSchema {
  const copy: JsonSchema = {...schema}
  if (Array.isArray(copy.type)) {
    const nonNull = copy.type.filter((type) => type !== 'null')
    copy.type = nonNull.length === 1 ? nonNull[0] : nonNull
  }
  if (copy.enum) {
    copy.enum = copy.enum.filter((value) => value !== null)
  }
  return copy
}

export interface ResolvedSchema {
  schema: JsonSchema
  /**
   * The context after resolution, carrying every `$ref` traversed to reach the schema. Recursion into
   * properties/items must continue from this context (not the caller's), so a cycle that re-enters one of
   * those refs through a property (the shape STJ emits for self-referential DTOs) is detected instead of
   * overflowing the stack.
   */
  ctx: SchemaContext
}

export function resolveSchema(schema: JsonSchema, ctx: SchemaContext): ResolvedSchema {
  assertSupportedComposition(schema, ctx.path)

  if (!schema.$ref) {
    return {schema, ctx}
  }

  if (!schema.$ref.startsWith('#/')) {
    throw new UnsupportedJsonSchemaError(ctx.path, `only local JSON Pointer $ref values are supported (${schema.$ref})`)
  }

  if (ctx.resolvingRefs.has(schema.$ref)) {
    throw new UnsupportedJsonSchemaError(ctx.path, `cyclic $ref detected (${schema.$ref})`)
  }

  const target = resolveJsonPointer(ctx.root, schema.$ref, ctx.path)
  return resolveSchema(target, {
    root: ctx.root,
    path: `${ctx.path}${schema.$ref}`,
    resolvingRefs: new Set([...ctx.resolvingRefs, schema.$ref]),
  })
}

export function childContext(ctx: SchemaContext, segment: string): SchemaContext {
  return {
    root: ctx.root,
    path: `${ctx.path}.${segment}`,
    resolvingRefs: ctx.resolvingRefs,
  }
}

export function formatPropertyName(key: string): string {
  if (/^[A-Za-z_$][\w$]*$/.test(key)) {
    return key
  }
  return JSON.stringify(key)
}

/**
 * Collects the property paths of every `x-elarion-file` node in a params/result schema (`[]` when the
 * schema itself is the file, `'*'` for array items), so the generated client knows where to convert
 * between native `File` values and the base64 wire envelope. Deterministic: property order follows the
 * schema document.
 */
export function collectFilePaths(schema: JsonSchema, ctx: SchemaContext): string[][] {
  return collectMarkedPaths(schema, ctx, 'x-elarion-file')
}

/**
 * Collects the property paths of every `x-elarion-upload` node in a params/result schema, in the notation of
 * {@link collectFilePaths}, so the generated client knows where to upload `File`/`Blob` values before a call.
 */
export function collectUploadPaths(schema: JsonSchema, ctx: SchemaContext): string[][] {
  return collectUploadNodes(schema, ctx).map((node) => node.path)
}

/** A marked node of a params/result schema: its path (notation of {@link collectFilePaths}) and its resolved schema. */
export interface MarkedNode {
  path: string[]
  schema: JsonSchema
}

/**
 * Collects every `x-elarion-upload` node of a params/result schema with its resolved schema, which carries the member's
 * declared limits (`x-elarion-max-bytes`, `x-elarion-content-types`, `x-elarion-file-extensions`).
 */
export function collectUploadNodes(schema: JsonSchema, ctx: SchemaContext): MarkedNode[] {
  const nodes: MarkedNode[] = []
  visitMarkedNodes(schema, ctx, [], nodes, 'x-elarion-upload')
  return nodes
}

type PayloadMarker = 'x-elarion-file' | 'x-elarion-upload'

function collectMarkedPaths(schema: JsonSchema, ctx: SchemaContext, marker: PayloadMarker): string[][] {
  const nodes: MarkedNode[] = []
  visitMarkedNodes(schema, ctx, [], nodes, marker)
  return nodes.map((node) => node.path)
}

function visitMarkedNodes(
  schema: JsonSchema,
  ctx: SchemaContext,
  prefix: string[],
  nodes: MarkedNode[],
  marker: PayloadMarker
): void {
  const {schema: resolved, ctx: resolvedCtx} = resolveSchema(schema, ctx)
  if (resolved[marker] === true) {
    nodes.push({path: prefix, schema: resolved})
    return
  }

  if (resolved.items) {
    visitMarkedNodes(stripNullable(resolved.items), childContext(resolvedCtx, 'items'), [...prefix, '*'], nodes, marker)
  }

  if (resolved.anyOf && collectMarkedPathsInUnion(resolved, resolvedCtx, marker)) {
    // A file inside a union case cannot be converted at a fixed path: which case is active is only known per value.
    throw new UnsupportedJsonSchemaError(resolvedCtx.path, `${marker} payloads inside an anyOf union are not supported`)
  }

  if (resolved.properties) {
    for (const [key, property] of Object.entries(resolved.properties)) {
      visitMarkedNodes(property, childContext(resolvedCtx, `properties.${key}`), [...prefix, key], nodes, marker)
    }
  }
}

/**
 * The alternatives of a union schema (`anyOf`) — the shape the server exports for a C# 15 union: the active case
 * is written without a wrapper or discriminator, each alternative is one case's schema, and the JSON types of all
 * cases (plus `null`) are collected on the union node itself. Object cases are exported without their own `type`,
 * so an alternative without one is typed from its keywords (`properties` → object, `items` → array) or, failing
 * that, from the union's single non-null type. Returns `undefined` for a schema that is not a union.
 */
export function unionAlternatives(schema: JsonSchema): JsonSchema[] | undefined {
  if (!schema.anyOf) {
    return undefined
  }

  const unionTypes = Array.isArray(schema.type)
    ? schema.type.filter((type) => type !== 'null')
    : schema.type !== undefined && schema.type !== 'null' ? [schema.type] : []
  return schema.anyOf.map((alternative) => {
    const member = alternative as JsonSchema
    if (member.type !== undefined || member.$ref !== undefined || member.enum !== undefined) {
      return member
    }
    if (member.properties !== undefined) {
      return {...member, type: 'object'}
    }
    if (member.items !== undefined) {
      return {...member, type: 'array'}
    }
    return unionTypes.length === 1 ? {...member, type: unionTypes[0]} : member
  })
}

/** True for an alternative that only admits `null` (`{"type": "null"}`); it makes the union nullable instead. */
export function isNullOnly(schema: JsonSchema): boolean {
  return schema.type === 'null' || (Array.isArray(schema.type) && schema.type.every((type) => type === 'null'))
}

function collectMarkedPathsInUnion(schema: JsonSchema, ctx: SchemaContext, marker: PayloadMarker): boolean {
  return (unionAlternatives(schema) ?? []).some((alternative, index) =>
    collectMarkedPaths(alternative, childContext(ctx, `anyOf[${index}]`), marker).length > 0)
}

function assertSupportedComposition(schema: JsonSchema, path: string) {
  if (schema.oneOf) {
    throw new UnsupportedJsonSchemaError(path, 'oneOf is not supported')
  }
  if (schema.anyOf && !Array.isArray(schema.anyOf)) {
    throw new UnsupportedJsonSchemaError(path, 'anyOf must be an array of schemas')
  }
  if (schema.allOf) {
    throw new UnsupportedJsonSchemaError(path, 'allOf is not supported')
  }
}

function resolveJsonPointer(root: JsonSchema, ref: string, path: string): JsonSchema {
  const segments = ref
    .slice(2)
    .split('/')
    .map((segment) => segment.replace(/~1/g, '/').replace(/~0/g, '~'))

  let current: unknown = root
  for (const segment of segments) {
    // Array segments are indices — a reference into a union case (`#/properties/result/anyOf/0`).
    if (Array.isArray(current) && /^(0|[1-9]\d*)$/.test(segment) && Number(segment) < current.length) {
      current = current[Number(segment)]
      continue
    }
    if (!isObjectRecord(current) || !(segment in current)) {
      throw new UnsupportedJsonSchemaError(path, `could not resolve $ref ${ref}`)
    }
    current = current[segment]
  }

  if (!isObjectRecord(current)) {
    throw new UnsupportedJsonSchemaError(path, `$ref ${ref} does not point to a schema object`)
  }

  return current as JsonSchema
}

function isObjectRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value)
}
