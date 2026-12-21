import type {JsonSchema} from './schema.js'
import {
  baseType,
  childContext,
  constLiteral,
  formatPropertyName,
  isNullable,
  isNullOnly,
  resolveSchema,
  stripNullable,
  type SchemaContext,
  unionAlternatives,
} from './json-schema.js'

/**
 * @param strictObject emit an object schema that rejects unknown keys (`z.strictObject`) — used for the object cases
 *   of a union, mirroring the server's structural classifier, which rules out a case that does not declare a property
 *   present in the payload. Plain `z.object` would instead accept the first case whose required keys match and strip
 *   the others' properties.
 * @param uploadInput emit the params form of an `x-elarion-upload` member, which also accepts the `File`/`Blob` the
 *   client uploads before the call, instead of the reference string alone. `'reference'` is the params form of a
 *   client that uploads nothing itself (http-client.ts).
 */
export function jsonSchemaToZod(
  schema: JsonSchema,
  ctx: SchemaContext,
  indent = 0,
  strictObject = false,
  uploadInput: boolean | 'reference' = false
): string {
  const {schema: resolved, ctx: resolvedCtx} = resolveSchema(schema, ctx)
  const nullable = isNullable(resolved)
  const base = baseType(resolved)

  // Schemas validate the user-facing shape: a file field is a native File on both sides of a call (the
  // client encodes params after validation and decodes results before validation).
  if (resolved['x-elarion-file'] === true) {
    return nullish('z.instanceof(File)', nullable)
  }

  // Params validate before the upload, so they take the file itself (File extends Blob) or a reference; results
  // carry the reference. Declared limits reject a file before it is uploaded; a reference was checked when it was.
  if (resolved['x-elarion-upload'] === true) {
    return nullish(uploadInput === true ? `z.union([${uploadFileSchema(resolved)}, z.string()])` : 'z.string()', nullable)
  }

  // A single admitted value (`const`), such as the type discriminator of a polymorphic record's case: only that value.
  if (resolved.const !== undefined) {
    return nullish(`z.literal(${constLiteral(resolved, resolvedCtx)})`, nullable && resolved.const !== null)
  }

  if (resolved.enum) {
    const values = resolved.enum.filter((value) => value !== null)
    const allStrings = values.every((value) => typeof value === 'string')
    let zodExpression: string
    if (allStrings && values.length > 0) {
      zodExpression = `z.enum([${values.map((value) => JSON.stringify(value)).join(', ')}]${paramsArg(resolved, 'enum')})`
    } else {
      const literals = values.map((value) => `z.literal(${JSON.stringify(value)})`)
      zodExpression = literals.length === 1
        ? `z.literal(${JSON.stringify(values[0])}${paramsArg(resolved, 'enum')})`
        : `z.union([${literals.join(', ')}]${paramsArg(resolved, 'enum')})`
    }
    return nullish(zodExpression, nullable)
  }

  const alternatives = unionAlternatives(resolved)
  if (alternatives) {
    let unionNullable = nullable
    const members: string[] = []
    alternatives.forEach((alternative, index) => {
      const {schema: member, ctx: memberCtx} = resolveSchema(alternative, childContext(resolvedCtx, `anyOf[${index}]`))
      unionNullable ||= isNullable(member)
      if (isNullOnly(member)) {
        return
      }
      const memberSchema = jsonSchemaToZod(stripNullable(member), memberCtx, indent, true, uploadInput)
      if (!members.includes(memberSchema)) {
        members.push(memberSchema)
      }
    })
    const union = members.length === 0 ? 'z.never()' : members.length === 1 ? members[0] : `z.union([${members.join(', ')}])`
    return nullish(union, unionNullable)
  }

  if (base === 'string') {
    return nullish(stringSchema(resolved), nullable)
  }
  if (base === 'number' || base === 'integer') {
    return nullish(numberSchema(resolved, base), nullable)
  }
  if (base === 'boolean') {
    return nullish('z.boolean()', nullable)
  }

  if (base === 'array' && resolved.items) {
    // The item schema goes in unstripped: the recursion handles item-level nullability, so a
    // `["string","null"]` item emits `z.string().nullish()` and a legal `["a", null]` element validates.
    // Nullability is only ever stripped at the top-level params/result envelope.
    const itemSchema = jsonSchemaToZod(resolved.items, childContext(resolvedCtx, 'items'), indent, false, uploadInput)
    return nullish(arraySchema(`z.array(${itemSchema})`, resolved), nullable)
  }

  if (base === 'object' && resolved.properties) {
    const required = new Set(resolved.required ?? [])
    const pad = '  '.repeat(indent + 1)
    const fields = Object.entries(resolved.properties).map(([key, property]) => {
      let fieldSchema = jsonSchemaToZod(
        property, childContext(resolvedCtx, `properties.${key}`), indent + 1, false, uploadInput)
      if (!required.has(key)) {
        fieldSchema += '.optional()'
      } else if (uploadInput !== false && fieldSchema.endsWith(NULLISH)) {
        // A required params member that admits null ([PresenceRequired], ADR-0129) must be sent: null, never left out.
        // Results keep .nullish(): the server omits a null member (WhenWritingNull).
        fieldSchema = `${fieldSchema.slice(0, -NULLISH.length)}.nullable()`
      }
      return `${pad}${formatPropertyName(key)}: ${fieldSchema},`
    })
    const factory = strictObject ? 'z.strictObject' : 'z.object'
    return nullish(`${factory}({\n${fields.join('\n')}\n${'  '.repeat(indent)}})`, nullable)
  }

  return 'z.unknown()'
}

// The File/Blob arm of an upload member, refined by its declared limits (ADR-0100, ADR-0105) with the server's messages.
// Each issue's params carry the server's error code and the limit (`{ code: 'upload.too_large', maxBytes }`), so a Zod
// error map words it in the application's language. The media type is compared as the server compares it:
// case-insensitively, parameters ignored, and an untyped blob as the application/octet-stream the uploader sends for
// it; the extension against the end of the name the uploader sends (a Blob has none).
function uploadFileSchema(schema: JsonSchema): string {
  let expression = 'z.instanceof(Blob)'
  const maxBytes = schema['x-elarion-max-bytes']
  if (maxBytes !== undefined) {
    expression += refinement(
      `(file) => file.size <= ${maxBytes}`,
      `The file is larger than the accepted ${maxBytes} bytes.`,
      {code: 'upload.too_large', maxBytes})
  }
  const contentTypes = schema['x-elarion-content-types']
  if (contentTypes !== undefined && contentTypes.length > 0) {
    const accepted = contentTypes.map((type) => type.split(';')[0].trim().toLowerCase())
    expression += refinement(
      `(file) => ${JSON.stringify(accepted)}.includes(((file.type || 'application/octet-stream')`
      + `.split(';')[0] ?? '').trim().toLowerCase())`,
      `Files of this type are not accepted here; expected ${contentTypes.join(', ')}.`,
      {code: 'upload.content_type', contentTypes})
  }
  const fileExtensions = schema['x-elarion-file-extensions']
  if (fileExtensions !== undefined && fileExtensions.length > 0) {
    const accepted = fileExtensions.map((extension) => {
      const lower = extension.trim().toLowerCase()
      return lower.startsWith('.') ? lower : `.${lower}`
    })
    expression += refinement(
      `(file) => { const name = (file instanceof File ? file.name : '').toLowerCase(); `
      + `return ${JSON.stringify(accepted)}.some((extension) => name.length > extension.length && name.endsWith(extension)) }`,
      `The file does not have an accepted extension; expected ${fileExtensions.join(', ')}.`,
      {code: 'upload.file_extension', fileExtensions})
  }
  return expression
}

// A refinement in the `{ message, params }` form Zod v3 and v4 share; `params` reaches the issue (code "custom").
function refinement(check: string, message: string, params: Record<string, unknown>): string {
  return `.refine(${check}, { message: ${JSON.stringify(message)}, params: ${JSON.stringify(params)} })`
}

const NULLISH = '.nullish()'

function nullish(expression: string, nullable: boolean): string {
  return nullable ? `${expression}${NULLISH}` : expression
}

// A Zod check call carrying, as its last argument, the explicit DataAnnotations message the server exporter
// attached to the check's JSON Schema keyword. Checks take the plain-string message form, which Zod v3 and v4
// both accept without deprecation. No message → no argument, so message-free schemas stay byte-identical.
function check(name: string, args: readonly string[], schema: JsonSchema, keyword: string): string {
  const message = errorMessage(schema, keyword)
  return `.${name}(${(message === undefined ? args : [...args, JSON.stringify(message)]).join(', ')})`
}

// Schema constructors (z.enum, z.literal, z.union) take the message as `{ message }`, the one params form
// Zod v3 (no string shorthand there) and v4 share.
function paramsArg(schema: JsonSchema, keyword: string): string {
  const message = errorMessage(schema, keyword)
  return message === undefined ? '' : `, { message: ${JSON.stringify(message)} }`
}

function errorMessage(schema: JsonSchema, keyword: string): string | undefined {
  return schema['x-elarion-error-messages']?.[keyword]
}

// Constraint keywords apply to the inner type in a deterministic modifier order — base type, then
// `.int()`, then bounds (min-side before max-side), then format/regex refinements — with `.nullish()`
// always appended last by the caller.
function stringSchema(schema: JsonSchema): string {
  let expression = 'z.string()'
  if (schema.minLength !== undefined) {
    expression += check('min', [String(schema.minLength)], schema, 'minLength')
  }
  if (schema.maxLength !== undefined) {
    expression += check('max', [String(schema.maxLength)], schema, 'maxLength')
  }
  if (schema.format === 'uuid') {
    expression += check('uuid', [], schema, 'format')
  } else if (schema.format === 'email') {
    expression += check('email', [], schema, 'format')
  } else if (schema.format === 'uri') {
    expression += check('url', [], schema, 'format')
  }
  if (schema.pattern !== undefined) {
    // new RegExp(<JSON string literal>) is deterministic and safe for any pattern content (slashes,
    // quotes, backslashes) — a /.../ regex literal would need its own escaping rules.
    expression += check('regex', [`new RegExp(${JSON.stringify(schema.pattern)})`], schema, 'pattern')
  }
  return expression
}

function numberSchema(schema: JsonSchema, base: string): string {
  let expression = 'z.number()'
  if (base === 'integer') {
    expression += '.int()'
  }
  if (schema.minimum !== undefined) {
    expression += check('gte', [String(schema.minimum)], schema, 'minimum')
  }
  if (schema.exclusiveMinimum !== undefined) {
    expression += check('gt', [String(schema.exclusiveMinimum)], schema, 'exclusiveMinimum')
  }
  if (schema.maximum !== undefined) {
    expression += check('lte', [String(schema.maximum)], schema, 'maximum')
  }
  if (schema.exclusiveMaximum !== undefined) {
    expression += check('lt', [String(schema.exclusiveMaximum)], schema, 'exclusiveMaximum')
  }
  if (schema.multipleOf !== undefined) {
    // Zod compares with a float-safe remainder, so 0.3 is a multiple of 0.1 although 0.3 % 0.1 is not 0 in IEEE 754.
    expression += check('multipleOf', [String(schema.multipleOf)], schema, 'multipleOf')
  }
  return expression
}

function arraySchema(expression: string, schema: JsonSchema): string {
  let result = expression
  if (schema.minItems !== undefined) {
    result += check('min', [String(schema.minItems)], schema, 'minItems')
  }
  if (schema.maxItems !== undefined) {
    result += check('max', [String(schema.maxItems)], schema, 'maxItems')
  }
  return result
}
