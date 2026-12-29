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
 * What a schema is for (ADR-0316).
 *
 * - `answer`: a result, an event, the data of a declared error. The server may be newer than this client, so what only a
 *   newer server sends passes: an enum value or a kind the client does not know, a member it does not know, and a value
 *   outside a declared limit. A known member that is missing or has another type is refused.
 * - `exact`: an answer that holds nothing this client does not know, limits aside. The cases of a union without a
 *   discriminator are tried like this first, since only their members and values tell them apart.
 * - `params`: a request, checked in full before it is sent. An `x-elarion-upload` member also accepts the `File`/`Blob`
 *   the client uploads before the call.
 * - `params-reference`: the same for a client that uploads nothing itself (http-client.ts), so such a member is the
 *   reference alone.
 */
export type ZodUse = 'answer' | 'exact' | 'params' | 'params-reference'

/**
 * How an object schema treats a member it does not declare. `strict` refuses it: the object cases of a union, as the
 * server's structural classifier rules out a case that does not declare a property present in the payload; a plain
 * object would accept the first case whose required keys match and strip the others' properties. `open` keeps it: the
 * same cases for an answer of a newer server, tried after every exact one.
 */
type ObjectMode = 'strip' | 'strict' | 'open'

/** The names of the functions `answerHelperLines` writes; a file whose schemas call one needs its lines. */
const OTHER_KIND = 'otherKind'
const HAS_NONE_OF = 'hasNoneOf'

/** The Zod schema of `schema` as source text. */
export function jsonSchemaToZod(
  schema: JsonSchema,
  ctx: SchemaContext,
  use: ZodUse,
  indent = 0,
  objectMode: ObjectMode = 'strip'
): string {
  const {schema: resolved, ctx: resolvedCtx} = resolveSchema(schema, ctx)
  const nullable = isNullable(resolved)
  const base = baseType(resolved)
  const answer = use === 'answer' || use === 'exact'

  // Schemas validate the user-facing shape: a file field is a native File on both sides of a call (the
  // client encodes params after validation and decodes results before validation).
  if (resolved['x-elarion-file'] === true) {
    return nullish('z.instanceof(File)', nullable)
  }

  // Params validate before the upload, so they take the file itself (File extends Blob) or a reference; results
  // carry the reference. Declared limits reject a file before it is uploaded; a reference was checked when it was.
  if (resolved['x-elarion-upload'] === true) {
    return nullish(use === 'params' ? `z.union([${uploadFileSchema(resolved)}, z.string()])` : 'z.string()', nullable)
  }

  // A single admitted value (`const`), such as the type discriminator of a polymorphic record's case: only that value.
  if (resolved.const !== undefined) {
    return nullish(`z.literal(${constLiteral(resolved, resolvedCtx)})`, nullable && resolved.const !== null)
  }

  if (resolved.enum) {
    const values = resolved.enum.filter((value) => value !== null)
    if (use === 'answer' && values.length > 0) {
      return nullish(openEnum(values), nullable)
    }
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
    const cases: { schema: JsonSchema; ctx: SchemaContext }[] = []
    alternatives.forEach((alternative, index) => {
      const {schema: member, ctx: memberCtx} = resolveSchema(alternative, childContext(resolvedCtx, `anyOf[${index}]`))
      unionNullable ||= isNullable(member)
      if (isNullOnly(member)) {
        return
      }
      cases.push({schema: stripNullable(member), ctx: memberCtx})
    })
    const render = (mode: ObjectMode, caseUse: ZodUse = use): string[] =>
      [...new Set(cases.map((entry) => jsonSchemaToZod(entry.schema, entry.ctx, caseUse, indent, mode)))]
    let members = render('strict')
    if (use === 'answer') {
      const kinds = discriminatorOf(cases)
      if (kinds !== undefined) {
        members = [...render('strip'), `${OTHER_KIND}(${JSON.stringify(kinds.member)}, ${JSON.stringify(kinds.values)})`]
      } else if (members.length === 1) {
        members = render('strip')
      } else {
        // The exact cases first, so the right one is found; then the same ones with values and members this client does not
        // know. A member of another case is known: here it would hide that one of that case is missing or has another type.
        const open = cases.map((entry) => {
          const others = membersOfOthers(entry, cases)
          return jsonSchemaToZod(entry.schema, entry.ctx, use, indent, 'open')
            + (others.length > 0 ? `.refine(${HAS_NONE_OF}(${JSON.stringify(others)}))` : '')
        })
        members = [...new Set([...render('strict', 'exact'), ...open])]
      }
    }
    const union = members.length === 0 ? 'z.never()' : members.length === 1 ? members[0] : `z.union([${members.join(', ')}])`
    return nullish(union, unionNullable)
  }

  if (base === 'string') {
    return nullish(answer ? 'z.string()' : stringSchema(resolved), nullable)
  }
  if (base === 'number' || base === 'integer') {
    return nullish(answer ? 'z.number()' : numberSchema(resolved, base), nullable)
  }
  if (base === 'boolean') {
    return nullish('z.boolean()', nullable)
  }

  if (base === 'array' && resolved.items) {
    // The item schema goes in unstripped: the recursion handles item-level nullability, so a
    // `["string","null"]` item emits `z.string().nullish()` and a legal `["a", null]` element validates.
    // Nullability is only ever stripped at the top-level params/result envelope.
    const itemSchema = jsonSchemaToZod(resolved.items, childContext(resolvedCtx, 'items'), use, indent)
    const array = `z.array(${itemSchema})`
    return nullish(answer ? array : arraySchema(array, resolved), nullable)
  }

  if (base === 'object' && resolved.properties) {
    const required = new Set(resolved.required ?? [])
    const pad = '  '.repeat(indent + 1)
    const fields = Object.entries(resolved.properties).map(([key, property]) => {
      let fieldSchema = jsonSchemaToZod(property, childContext(resolvedCtx, `properties.${key}`), use, indent + 1)
      if (!required.has(key)) {
        fieldSchema += '.optional()'
      } else if (answer && fieldSchema === 'z.unknown()') {
        // Zod 3 takes a missing member for one of any type, Zod 4 does not.
        fieldSchema += '.refine((value) => value !== undefined)'
      } else if (!answer && fieldSchema.endsWith(NULLISH)) {
        // A required params member that admits null ([PresenceRequired], ADR-0129) must be sent: null, never left out.
        // Results keep .nullish(): the server omits a null member (WhenWritingNull).
        fieldSchema = `${fieldSchema.slice(0, -NULLISH.length)}.nullable()`
      }
      return `${pad}${formatPropertyName(key)}: ${fieldSchema},`
    })
    const factory = objectMode === 'strict' || use === 'exact' ? 'z.strictObject' : 'z.object'
    const object = `${factory}({\n${fields.join('\n')}\n${'  '.repeat(indent)}})`
    return nullish(objectMode === 'open' ? `${object}.passthrough()` : object, nullable)
  }

  // A dictionary, or an object the schema does not describe further.
  if (answer && base === 'object') {
    const values = resolved.additionalProperties
    const valueSchema = typeof values === 'object'
      ? jsonSchemaToZod(values, childContext(resolvedCtx, 'additionalProperties'), use, indent)
      : 'z.unknown()'
    return nullish(`z.record(z.string(), ${valueSchema})`, nullable)
  }

  return 'z.unknown()'
}

/** The lines a file needs beside the schemas in `source`: the functions they call. */
export function answerHelperLines(source: readonly string[]): string[] {
  const calls = (name: string): boolean => source.some((line) => line.includes(`${name}(`))
  return [...(calls(OTHER_KIND) ? otherKindLines() : []), ...(calls(HAS_NONE_OF) ? hasNoneOfLines() : [])]
}

function hasNoneOfLines(): string[] {
  return [
    '// A case of a union without a discriminator that has more members than this client knows: the ones a newer server added.',
    '// A member of another case is none of them, so an answer in which one is missing or has another type does not pass as',
    '// this case.',
    `function ${HAS_NONE_OF}(members: readonly string[]): (value: object) => boolean {`,
    '  return (value) => members.every((member) => (value as Record<string, unknown>)[member] === undefined)',
    '}',
    '',
  ]
}

// The members the other cases have and this one has not.
function membersOfOthers(own: { schema: JsonSchema }, cases: readonly { schema: JsonSchema }[]): string[] {
  const known = Object.keys(own.schema.properties ?? {})
  return own.schema.properties === undefined
    ? []
    : [...new Set(cases.flatMap(({schema}) => Object.keys(schema.properties ?? {})))].filter((member) => !known.includes(member))
}

function otherKindLines(): string[] {
  return [
    '// An object of a kind this client does not know, sent by a newer server: it passes unchanged. Its type is never, so',
    '// the types go on naming the known kinds only.',
    `function ${OTHER_KIND}(member: string, known: readonly unknown[]) {`,
    '  return z.custom<never>((value) => {',
    "    if (typeof value !== 'object' || value === null || Array.isArray(value)) return false",
    '    const kind = (value as Record<string, unknown>)[member]',
    '    return typeof kind === typeof known[0] && !known.includes(kind)',
    '  })',
    '}',
    '',
  ]
}

// An enum of an answer: any value of the JSON type its known values have. The type parameter keeps the inferred type
// closed.
function openEnum(values: readonly unknown[]): string {
  const type = values.map((value) => JSON.stringify(value)).join(' | ')
  const jsonTypes = [...new Set(values.map((value) => typeof value))]
  const check = jsonTypes.map((jsonType) => `typeof value === '${jsonType}'`).join(' || ')
  return `z.custom<${type}>((value) => ${check})`
}

// The member that tells the cases of a union apart: required in each, with one constant value per case, all of one JSON
// type. The server exports the type discriminator of a polymorphic record this way; a C# union has none.
function discriminatorOf(
  cases: readonly { schema: JsonSchema; ctx: SchemaContext }[]
): { member: string; values: unknown[] } | undefined {
  for (const member of Object.keys(cases[0]?.schema.properties ?? {})) {
    const values = cases.map(({schema, ctx}) => {
      const property = schema.properties?.[member]
      return property !== undefined && schema.required?.includes(member)
        ? resolveSchema(property, childContext(ctx, `properties.${member}`)).schema.const
        : undefined
    })
    const type = typeof values[0]
    if ((type === 'string' || type === 'number') && values.every((value) => typeof value === type)
      && new Set(values).size === values.length) {
      return {member, values}
    }
  }
  return undefined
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
