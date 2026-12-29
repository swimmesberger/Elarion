import {afterEach, beforeEach, describe, expect, it, vi} from 'vitest'
import {mkdirSync, mkdtempSync, readFileSync, symlinkSync, writeFileSync} from 'node:fs'
import {createServer} from 'node:http'
import {createRequire} from 'node:module'
import type {AddressInfo} from 'node:net'
import {tmpdir} from 'node:os'
import {dirname, join} from 'node:path'
import {pathToFileURL} from 'node:url'
import ts from 'typescript'
import {
  generateRpcClientFiles,
  UnsupportedJsonSchemaError,
  type JsonSchema,
  type RpcSchema,
} from '../src/generate.js'
import {typeCheck} from './type-check.js'

type FetchLike = (input: RequestInfo | URL, init?: RequestInit) => Promise<Response>

interface RequestOptionsForTests {
  signal?: AbortSignal
  headers?: HeadersInit
  idempotencyKey?: string | false
}

interface RpcClientForTests {
  call(method: string, params: unknown, options?: RequestOptionsForTests): Promise<unknown>
}

interface TestSpan {
  headers?: HeadersInit

  setError(error: unknown): void

  end(): void
}

interface TestInstrumentation {
  startSpan(context: { methods: readonly string[] }): TestSpan | undefined
}

interface ClientOptionsForTests {
  url?: string | URL
  fetch?: FetchLike
  headers?: HeadersInit | ((context: { methods: readonly string[] }) => HeadersInit | Promise<HeadersInit>)
  queryMethod?: 'QUERY' | 'POST'
  validateParams?: boolean
  validateResults?: boolean
  transformResult?: (method: string, result: unknown) => unknown
  instrumentation?: TestInstrumentation
  idempotency?: { enabled?: boolean; generateKey?: () => string }
}

type RpcErrorForTests = Error & {
  code: string
  status: number
  kind: string
  data?: unknown
  reference?: string
  readonly isValidation: boolean
  readonly isNotFound: boolean
  readonly isConflict: boolean
  readonly isForbidden: boolean
  readonly isBusinessRule: boolean
  readonly isUnauthorized: boolean
  readonly isDecisionRequired: boolean
  readonly isInternal: boolean
}

interface GeneratedClientModule {
  createRpcApi(options?: ClientOptionsForTests): RpcApiForTests

  createRpcClient(options?: ClientOptionsForTests): RpcClientForTests

  rpcPrefix: string
  RpcError: new (
    status: number,
    message: string,
    details?: { code?: string; data?: unknown; reference?: string; kind?: string }
  ) => RpcErrorForTests
  RpcTransportError: new (status: number, statusText: string, body: string) => Error
  RpcProtocolError: new (message: string) => Error
  RpcParamsValidationError: new (method: string, cause: unknown) => Error & {
    method: string
    cause?: unknown
    fieldErrors: Record<string, string[]>
  }
  isRetryable(error: unknown): boolean
  isServiceUnavailable(error: unknown): boolean
}

interface RpcApiForTests {
  math: {
    add(params: unknown, options?: RequestOptionsForTests): Promise<unknown>
  }
  user: {
    get(params: unknown, options?: RequestOptionsForTests): Promise<unknown>
  }

  $client: RpcClientForTests
}

// One request as the test server saw it: the operation's URL, the HTTP method, the headers and the JSON body.
interface RecordedRequest {
  url: string
  method: string | undefined
  headers: Headers
  body: unknown
}

function recordRequest(input: RequestInfo | URL, init?: RequestInit): RecordedRequest {
  return {
    url: input.toString(),
    method: init?.method,
    headers: new Headers(init?.headers),
    body: init?.body === undefined || init?.body === null ? undefined : JSON.parse(String(init.body)),
  }
}

describe('RPC client generator', () => {
  it('generates stable TypeScript and Zod output for common schema shapes', () => {
    const schema = {
      methods: {
        'z.second': {
          params: {
            type: 'object',
            properties: {
              id: {type: 'string', format: 'uuid'},
            },
            required: ['id'],
          },
          result: {
            type: 'object',
            properties: {
              ok: {type: 'boolean'},
            },
            required: ['ok'],
          },
        },
        'a.first': {
          params: {
            type: 'object',
            properties: {
              name: {type: 'string'},
              nickname: {type: ['string', 'null']},
              tags: {
                type: 'array',
                items: {type: 'string'},
              },
              status: {
                enum: ['Open', 'Closed', null],
              },
            },
            required: ['name', 'nickname', 'tags', 'status'],
          },
          result: {
            type: 'object',
            properties: {
              count: {type: 'integer'},
              maybe: {type: ['number', 'null']},
              state: {enum: ['Open', 'Closed', null]},
            },
            required: ['count', 'maybe', 'state'],
          },
        },
      },
    } satisfies RpcSchema

    const generated = generateRpcClientFiles(schema, {
      generatedBy: 'test-generator',
      sourceLabel: 'test-schema.json',
    })

    expect(generated.typesSource).toContain('// Auto-generated by test-generator')
    expect(generated.typesSource.indexOf('"a.first"')).toBeLessThan(
      generated.typesSource.indexOf('"z.second"')
    )
    // A required params member that admits null must be sent (ADR-0129): null, not undefined.
    expect(generated.typesSource).toContain('nickname: string | null\n')
    expect(generated.typesSource).toContain('tags: string[]')
    expect(generated.typesSource).toContain('status: ("Open" | "Closed") | null\n')
    expect(generated.schemasSource).toContain('maybe: z.number().nullish(),')
    expect(generated.schemasSource).toContain('status: z.enum(["Open", "Closed"]).nullable(),')
    // An answer takes any value of the enum's JSON type (spec 0162); its type names the known ones.
    expect(generated.schemasSource).toContain('state: z.custom<"Open" | "Closed">((value) => typeof value === \'string\').nullish(),')
    expect(generated.schemasSource).toContain('export const rpcParamsSchemas = {')
    expect(generated.schemasSource).toContain('export type RpcParamsSchemas = typeof rpcParamsSchemas')
    expect(generated.schemasSource).toContain('id: z.string().uuid(),')
    expect(generated.schemasSource).toContain('nickname: z.string().nullable(),')
    expect(generated.schemasSource.indexOf('export const rpcParamsSchemas')).toBeLessThan(
      generated.schemasSource.indexOf('export const rpcResultSchemas')
    )
    expect(generated.clientSource).toContain("import type { RpcMethods } from './rpc-types.js'")
    expect(generated.clientSource).toContain("import { rpcErrorDataSchemas, rpcParamsSchemas, rpcResultSchemas } from './rpc-schemas.js'")
    expect(generated.clientSource).toContain('export interface RpcApi')
    expect(generated.clientSource).toContain('readonly "a": {')
    expect(generated.clientSource).toContain('readonly "first": RpcEndpoint<"a.first">')
    expect(generated.clientSource).toContain('export function createRpcClient')
    expect(generated.clientSource).toContain('export function createRpcApi')
  })

  it('preserves nullable array items in types and Zod schemas', () => {
    const schema = {
      methods: {
        'nullable.items': {
          params: {
            type: 'object',
            properties: {
              tags: {
                type: 'array',
                items: {type: ['string', 'null']},
              },
            },
            required: ['tags'],
          },
          result: {
            type: 'array',
            items: {type: ['number', 'null']},
          },
        },
      },
    } satisfies RpcSchema

    const generated = generateRpcClientFiles(schema)

    // Item-level nullability survives: a legal ["a", null] element must validate.
    expect(generated.typesSource).toContain('tags: (string | null | undefined)[]')
    expect(generated.typesSource).toContain('result: (number | null | undefined)[]')
    expect(generated.schemasSource).toContain('tags: z.array(z.string().nullish()),')
    expect(generated.schemasSource).toContain('"nullable.items": z.array(z.number().nullish()),')
  })

  it('makes an unrequired nullable enum an optional key, as the server exports C# Nullable<TEnum>', () => {
    // A string-enum converter exports a nullable enum as a bare value list with no "type" keyword; the
    // server leaves it out of "required" (ADR-0082), so callers may omit the key entirely.
    const schema = {
      methods: {
        'meters.create': {
          params: {
            type: 'object',
            properties: {
              label: {type: 'string'},
              medium: {enum: ['Water', 'Power', null]},
            },
            required: ['label'],
          },
          result: {type: 'boolean'},
        },
      },
    } satisfies RpcSchema

    const generated = generateRpcClientFiles(schema)

    expect(generated.typesSource).toContain('medium?: ("Water" | "Power") | null | undefined')
    expect(generated.schemasSource).toContain('medium: z.enum(["Water", "Power"]).nullish().optional(),')
  })

  it('maps a C# union (anyOf, as System.Text.Json 11 exports it) to a TypeScript union and a Zod union', () => {
    // The exact shape JsonSchemaExporter produces for `union ProductLookup(Found, Missing)`: object cases without
    // their own "type", the cases' JSON types (plus null) collected on the union node.
    const foundCase = {
      properties: {name: {type: 'string'}, stock: {type: 'integer'}},
      required: ['name', 'stock'],
    }
    const missingCase = {
      properties: {reason: {type: 'integer'}, retired: {type: 'boolean', default: false}},
      required: ['reason'],
    }
    const schema = {
      methods: {
        'products.lookup': {
          params: {
            type: 'object',
            properties: {
              id: {type: 'integer'},
              filter: {anyOf: [{type: 'integer'}, {type: ['string', 'null']}]},
            },
            required: ['id', 'filter'],
          },
          result: {
            type: 'object',
            properties: {
              result: {type: ['object', 'null'], anyOf: [foundCase, missingCase]},
              history: {type: 'array', items: {type: ['object', 'null'], anyOf: [foundCase, missingCase]}},
            },
            required: ['history'],
          },
        },
      },
    } satisfies RpcSchema

    const generated = generateRpcClientFiles(schema)

    expect(generated.typesSource).toContain('filter: number | string | null\n')
    expect(generated.typesSource).toMatch(/result\?: \{\n\s+name: string\n\s+stock: number\n\s+\} \| \{\n\s+reason: number\n\s+retired\?: boolean\n\s+\} \| null \| undefined/)
    // A union element type is parenthesized inside an array.
    expect(generated.typesSource).toMatch(/history: \(\{[\s\S]+\| null \| undefined\)\[\]/)
    expect(generated.schemasSource).toContain('filter: z.union([z.number().int(), z.string()]).nullable(),')
    // Object cases are strict, like the server's structural classifier: a payload carrying another case's
    // properties matches no case instead of being stripped into the first one. An answer tries the same cases again,
    // open, so a member only a newer server knows passes (spec 0162).
    expect(generated.schemasSource).toMatch(/result: z\.union\(\[z\.strictObject\(\{\n\s+name: z\.string\(\),\n\s+stock: z\.number\(\),\n\s+\}\), z\.strictObject\(\{\n\s+reason: z\.number\(\),\n\s+retired: z\.boolean\(\)\.optional\(\),\n\s+\}\), z\.object\(\{\n\s+name: z\.string\(\),\n\s+stock: z\.number\(\),\n\s+\}\)\.passthrough\(\)\.refine\(hasNoneOf\(\["reason","retired"\]\)\), z\.object\(\{\n\s+reason: z\.number\(\),\n\s+retired: z\.boolean\(\)\.optional\(\),\n\s+\}\)\.passthrough\(\)\.refine\(hasNoneOf\(\["name","stock"\]\)\)\]\)\.nullish\(\)\.optional\(\),/)
    expect(generated.schemasSource).not.toContain('z.unknown()')
  })

  it('resolves $ref union cases and collapses a single remaining case', () => {
    // Local pointers resolve against the method schema, like the `#/properties/...` references STJ emits.
    const schema = {
      methods: {
        'products.find': {
          params: {type: 'object', properties: {}},
          result: {
            anyOf: [
              {type: 'object', properties: {name: {type: 'string'}}, required: ['name']},
              {$ref: '#/anyOf/0'},
              {type: 'null'},
            ],
          },
        },
      },
    } satisfies RpcSchema

    const generated = generateRpcClientFiles(schema)

    // The duplicate collapses and the null-only alternative only makes the union nullable.
    expect(generated.typesSource).toMatch(/"products\.find": \{\n\s+params: \{\n\s+\}\n\s+result: \{\n\s+name: string\n\s+\}/)
    // One case is left, so there is nothing to tell apart: a plain object.
    expect(generated.schemasSource).toContain('"products.find": z.object({')
    expect(generated.schemasSource).not.toContain('z.union(')
    expect(generated.schemasSource).not.toContain('z.strictObject(')
  })

  it('types a member reached twice the same where the server references its first schema', () => {
    // The shape System.Text.Json exports for `StepGuideDto(string Title, StepTipDto? Tip = null)` reached twice: the
    // second `tip` is a `$ref` to the first, without a type of its own, and optional in both places.
    const step = (tip: JsonSchema): JsonSchema => ({
      type: 'object',
      properties: {title: {type: 'string'}, tip},
      required: ['title'],
    })
    const schema = {
      methods: {
        'guides.get': {
          params: {type: 'object', properties: {}},
          result: {
            type: 'object',
            properties: {
              first: step({
                type: ['object', 'null'],
                properties: {text: {type: 'string'}},
                required: ['text'],
                default: null,
              }),
              second: step({$ref: '#/properties/first/properties/tip', default: null}),
            },
            required: ['first', 'second'],
          },
        },
      },
    } satisfies RpcSchema

    const generated = generateRpcClientFiles(schema)

    const member = (source: string, name: string) =>
      source.match(new RegExp(`${name}: (?:z\\.object\\()?\\{[\\s\\S]*?\\n\\s+\\}\\)?[^\\n]*`))?.[0].slice(name.length)
    for (const source of [generated.typesSource, generated.schemasSource]) {
      expect(member(source, 'first')).toBeDefined()
      expect(member(source, 'second')).toBe(member(source, 'first'))
    }
    expect(generated.typesSource).toMatch(/tip\?: \{\n\s+text: string\n\s+\} \| null \| undefined/)
  })

  it('rejects an x-elarion-file payload inside a union case', () => {
    const schema = {
      methods: {
        'files.pick': {
          params: {type: 'object', properties: {}},
          result: {
            anyOf: [
              {type: 'object', 'x-elarion-file': true, properties: {data: {type: 'string'}}},
              {type: 'string'},
            ],
          },
        },
      },
    } satisfies RpcSchema

    expect(() => generateRpcClientFiles(schema)).toThrow(UnsupportedJsonSchemaError)
  })

  it('parenthesizes union item types in arrays', () => {
    const schema = {
      methods: {
        'colors.list': {
          params: {
            type: 'object',
            properties: {
              colors: {
                type: 'array',
                items: {enum: ['red', 'green']},
              },
            },
            required: ['colors'],
          },
          result: {type: 'boolean'},
        },
      },
    } satisfies RpcSchema

    const generated = generateRpcClientFiles(schema)

    // Without parentheses this would parse as `"red" | ("green"[])`.
    expect(generated.typesSource).toContain('colors: ("red" | "green")[]')
  })

  it('detects a property-level $ref cycle instead of overflowing the stack', () => {
    const schema = {
      methods: {
        'cyclic.tree': {
          params: {type: 'object', properties: {}},
          result: {
            type: 'object',
            properties: {
              a: {$ref: '#/properties/b'},
              b: {
                type: 'object',
                properties: {
                  back: {$ref: '#/properties/a'},
                },
              },
            },
          },
        },
      },
    } satisfies RpcSchema

    // The self-referential DTO shape STJ emits (pointer refs through properties) must raise the intended
    // unsupported-schema error, not a RangeError from unbounded recursion.
    expect(() => generateRpcClientFiles(schema)).toThrow(UnsupportedJsonSchemaError)
    expect(() => generateRpcClientFiles(schema)).toThrow(/cyclic \$ref detected/)
  })

  it('orders emitted API properties by code units, independent of host locale', () => {
    const schema = {
      methods: {
        'a.lower': {
          params: {type: 'object', properties: {}},
          result: {type: 'boolean'},
        },
        'B.upper': {
          params: {type: 'object', properties: {}},
          result: {type: 'boolean'},
        },
      },
    } satisfies RpcSchema

    const generated = generateRpcClientFiles(schema)

    // Code-unit order puts "B" (0x42) before "a" (0x61); localeCompare would flip them in most locales.
    expect(generated.clientSource.indexOf('readonly "B"')).toBeGreaterThan(-1)
    expect(generated.clientSource.indexOf('readonly "B"')).toBeLessThan(
      generated.clientSource.indexOf('readonly "a"')
    )
  })

  it('strips top-level params and result nullability', () => {
    const schema = {
      methods: {
        'nullable.topLevel': {
          params: {
            type: ['object', 'null'],
            properties: {
              id: {type: 'string'},
            },
            required: ['id'],
          },
          result: {
            type: ['number', 'null'],
          },
        },
      },
    } satisfies RpcSchema

    const generated = generateRpcClientFiles(schema)

    expect(generated.typesSource).toContain('params: {')
    expect(generated.typesSource).toContain('result: number')
    expect(generated.typesSource).not.toContain('result: number | null | undefined')
    expect(generated.schemasSource).toContain('"nullable.topLevel": z.number(),')
    expect(generated.schemasSource).toContain('"nullable.topLevel": z.object({')
  })

  it('maps constraint keywords onto deterministic Zod modifiers', () => {
    const schema = {
      methods: {
        'constraints.check': {
          params: {
            type: 'object',
            properties: {
              name: {type: 'string', minLength: 3, maxLength: 100},
              slug: {type: 'string', pattern: '^[a-z0-9-]+$'},
              path: {type: 'string', pattern: '^/api/v\\d+/users/'},
              email: {type: 'string', format: 'email'},
              website: {type: 'string', format: 'uri'},
              age: {type: 'integer', minimum: 0, maximum: 150},
              score: {type: 'number', exclusiveMinimum: 0, exclusiveMaximum: 1},
              tags: {
                type: 'array',
                items: {type: 'string', minLength: 1},
                minItems: 1,
                maxItems: 10,
              },
              note: {type: ['string', 'null'], minLength: 1, maxLength: 20},
            },
            required: ['name', 'slug', 'path', 'email', 'website', 'age', 'score', 'tags', 'note'],
          },
          result: {type: 'integer', minimum: 1},
        },
      },
    } satisfies RpcSchema

    const generated = generateRpcClientFiles(schema)

    expect(generated.schemasSource).toContain('name: z.string().min(3).max(100),')
    expect(generated.schemasSource).toContain('slug: z.string().regex(new RegExp("^[a-z0-9-]+$")),')
    // A slash-containing pattern survives verbatim through the JSON-stringified RegExp constructor form.
    expect(generated.schemasSource).toContain('path: z.string().regex(new RegExp("^/api/v\\\\d+/users/")),')
    expect(generated.schemasSource).toContain('email: z.string().email(),')
    expect(generated.schemasSource).toContain('website: z.string().url(),')
    expect(generated.schemasSource).toContain('age: z.number().int().gte(0).lte(150),')
    expect(generated.schemasSource).toContain('score: z.number().gt(0).lt(1),')
    expect(generated.schemasSource).toContain('tags: z.array(z.string().min(1)).min(1).max(10),')
    // Constraints apply to the inner type; the null wrapper stays outermost (.nullable(): note is a required member).
    expect(generated.schemasSource).toContain('note: z.string().min(1).max(20).nullable(),')
    // An answer carries none: the server may have widened a limit since (spec 0162).
    expect(generated.schemasSource).toContain('"constraints.check": z.number(),')
    // The plain TypeScript types are intentionally unchanged by constraints.
    expect(generated.typesSource).toContain('name: string')
    expect(generated.typesSource).toContain('age: number')
    expect(generated.typesSource).toContain('tags: string[]')
  })

  it('maps a decimal scale (multipleOf) onto Zod and the member limits', () => {
    const schema = {
      methods: {
        'cylinders.update': {
          params: {
            type: 'object',
            properties: {
              lengthMm: {
                type: ['number', 'null'],
                minimum: 1,
                maximum: 999.9,
                multipleOf: 0.1,
                'x-elarion-error-messages': {multipleOf: 'At most one decimal place.'},
              },
            },
          },
          result: {type: 'null'},
        },
      },
    } satisfies RpcSchema

    const generated = generateRpcClientFiles(schema)

    expect(generated.schemasSource).toContain(
      'lengthMm: z.number().gte(1).lte(999.9).multipleOf(0.1, "At most one decimal place.").nullish().optional(),')
    expect(generated.schemasSource).toContain(
      '    lengthMm: {\n      minimum: 1,\n      maximum: 999.9,\n      multipleOf: 0.1,\n    },')
    expect(generated.schemasSource).toContain('  readonly multipleOf?: number')
  })

  it('documents a result member visible only with a permission', () => {
    const schema = {
      methods: {
        'banking.preview': {
          params: {type: 'object', properties: {}},
          result: {
            type: 'object',
            properties: {
              row: {type: 'integer'},
              opening: {type: ['number', 'null'], 'x-elarion-visible-with': 'banking.read'},
              balance: {
                type: ['number', 'null'],
                'x-elarion-visible-with': ['settings.read', 'settings.write', 'banking.read'],
              },
            },
            required: ['row'],
          },
        },
      },
    } satisfies RpcSchema

    const generated = generateRpcClientFiles(schema)

    expect(generated.typesSource).toMatch(
      /\/\*\* Present only for callers holding the `banking\.read` permission\. \*\/\n\s*opening\?: number \| null \| undefined/)
    expect(generated.typesSource).toMatch(
      /\/\*\* Present only for callers holding any of the `settings\.read`, `settings\.write` or `banking\.read` permissions\. \*\/\n\s*balance\?: number \| null \| undefined/)
    expect(generated.typesSource).not.toMatch(/Present only[^\n]*\n\s*row/)
  })

  it('passes explicit constraint error messages to the matching Zod checks', () => {
    const schema = {
      methods: {
        'orders.create': {
          params: {
            type: 'object',
            properties: {
              code: {
                type: 'string',
                minLength: 3,
                maxLength: 20,
                pattern: '^[A-Z]{3}$',
                'x-elarion-error-messages': {
                  maxLength: 'Code must be at most 20 characters.',
                  pattern: 'Code must be three capital letters.',
                },
              },
              email: {type: 'string', format: 'email', 'x-elarion-error-messages': {format: 'Enter a valid address.'}},
              quantity: {
                type: 'integer',
                minimum: 1,
                exclusiveMaximum: 10,
                'x-elarion-error-messages': {minimum: 'At least one.', exclusiveMaximum: 'Fewer than "ten".'},
              },
              lines: {
                type: 'array',
                items: {type: 'string'},
                minItems: 1,
                'x-elarion-error-messages': {minItems: 'Add a line.'},
              },
              mode: {type: 'string', enum: ['fast', 'slow'], 'x-elarion-error-messages': {enum: 'Pick fast or slow.'}},
              level: {type: 'integer', enum: [1, 2], 'x-elarion-error-messages': {enum: 'Pick 1 or 2.'}},
              // [AllowedValues] on a nullable member: the exporter lists null in the enum, because the server lets it pass.
              days: {type: ['integer', 'null'], enum: [30, 90, 365, null]},
              note: {
                type: ['string', 'null'],
                maxLength: 5,
                'x-elarion-error-messages': {maxLength: 'Too long.'},
              },
            },
            required: ['code', 'email', 'quantity', 'lines', 'mode', 'level'],
          },
          result: {type: 'integer'},
        },
      },
    } satisfies RpcSchema

    const generated = generateRpcClientFiles(schema)

    // Only keywords with a message get the extra argument; the min-side bound here has none.
    expect(generated.schemasSource).toContain(
      'code: z.string().min(3).max(20, "Code must be at most 20 characters.")' +
      '.regex(new RegExp("^[A-Z]{3}$"), "Code must be three capital letters."),')
    expect(generated.schemasSource).toContain('email: z.string().email("Enter a valid address."),')
    // Messages are JSON string literals, so quotes inside a message are escaped.
    expect(generated.schemasSource).toContain(
      'quantity: z.number().int().gte(1, "At least one.").lt(10, "Fewer than \\"ten\\"."),')
    expect(generated.schemasSource).toContain('lines: z.array(z.string()).min(1, "Add a line."),')
    expect(generated.schemasSource).toContain('mode: z.enum(["fast", "slow"], { message: "Pick fast or slow." }),')
    expect(generated.schemasSource).toContain(
      'level: z.union([z.literal(1), z.literal(2)], { message: "Pick 1 or 2." }),')
    expect(generated.schemasSource).toContain('note: z.string().max(5, "Too long.").nullish().optional(),')
    expect(generated.schemasSource).toContain(
      'days: z.union([z.literal(30), z.literal(90), z.literal(365)]).nullish().optional(),')
  })

  it('resolves local JSON pointer references inside a method schema', () => {
    const schema = {
      methods: {
        'ea.summary': {
          params: {
            type: 'object',
            properties: {},
          },
          result: {
            type: 'object',
            properties: {
              incomeByCategory: {
                type: 'array',
                items: {
                  type: 'object',
                  properties: {
                    taxCategoryId: {type: 'string'},
                    netAmount: {type: 'number'},
                  },
                  required: ['taxCategoryId', 'netAmount'],
                },
              },
              expenseByCategory: {
                type: 'array',
                items: {
                  $ref: '#/properties/incomeByCategory/items',
                },
              },
            },
            required: ['incomeByCategory', 'expenseByCategory'],
          },
        },
      },
    } satisfies RpcSchema

    const generated = generateRpcClientFiles(schema)

    expect(generated.typesSource).toContain('expenseByCategory: {')
    expect(generated.typesSource).toContain('taxCategoryId: string')
    expect(generated.typesSource).not.toContain('expenseByCategory: unknown[]')
    expect(generated.schemasSource).toContain('expenseByCategory: z.array(z.object({')
  })

  it('fails fast for unsupported schema composition', () => {
    const schema = {
      methods: {
        'unsupported.oneOf': {
          params: {type: 'object', properties: {}},
          result: {
            oneOf: [{type: 'string'}, {type: 'number'}],
          },
        },
      },
    } satisfies RpcSchema

    expect(() => generateRpcClientFiles(schema)).toThrow(UnsupportedJsonSchemaError)
  })

  it('generates a fetch client with headers, AbortSignal, result transform, and validation', async () => {
    const generated = generateRpcClientFiles(rpcClientTestSchema())
    const clientModule = await loadGeneratedClient(generated.clientSource)
    const abort = new AbortController()
    const seenContexts: Array<{ methods: readonly string[] }> = []

    const fetchImpl: FetchLike = async (input, init) => {
      expect(input.toString()).toBe('https://example.test/rpc/math.add')
      expect(init?.method).toBe('POST')
      expect(init?.signal).toBe(abort.signal)

      const headers = new Headers(init?.headers)
      expect(headers.get('content-type')).toBe('application/json')
      expect(headers.get('accept')).toBe('application/json, application/problem+json')
      expect(headers.get('authorization')).toBe('Bearer test')
      expect(headers.get('x-request')).toBe('single')

      // The body is the params DTO itself: no envelope, no id, no method.
      expect(JSON.parse(String(init?.body))).toEqual({left: 1, right: 2})

      return jsonResponse('3')
    }

    const rpc = clientModule.createRpcApi({
      url: 'https://example.test/rpc',
      fetch: fetchImpl,
      headers: (context) => {
        seenContexts.push(context)
        return {Authorization: 'Bearer test'}
      },
      transformResult: (method, result) => method === 'math.add' ? Number(result) : result,
    })

    await expect(
      rpc.math.add({left: 1, right: 2}, {
        signal: abort.signal,
        headers: {'X-Request': 'single'},
      })
    ).resolves.toBe(3)
    expect(seenContexts).toEqual([{methods: ['math.add']}])
  })

  it('sends each operation to its own URL under the schema prefix, the url option, or /rpc', async () => {
    const urlFor = async (schemaPrefix: string | undefined, url?: string | URL): Promise<string> => {
      const schema = rpcClientTestSchema()
      if (schemaPrefix !== undefined) schema.prefix = schemaPrefix
      const clientModule = await loadGeneratedClient(generateRpcClientFiles(schema).clientSource)
      const seen: string[] = []
      const client = clientModule.createRpcClient({
        url,
        fetch: async (input) => {
          seen.push(input.toString())
          return jsonResponse(3)
        },
      })
      await client.call('math.add', {left: 1, right: 2})
      return seen[0]
    }

    // The schema's prefix is the default; a schema without one defaults to /rpc, an empty prefix maps at the root.
    expect(await urlFor('/api/v1')).toBe('/api/v1/math.add')
    expect(await urlFor(undefined)).toBe('/rpc/math.add')
    expect(await urlFor('')).toBe('/math.add')
    // The url option overrides it, relative or absolute, with or without a trailing slash, and as a URL object.
    expect(await urlFor('/rpc', '/proxy/rpc/')).toBe('/proxy/rpc/math.add')
    expect(await urlFor('/rpc', 'https://example.test/app/rpc')).toBe('https://example.test/app/rpc/math.add')
    expect(await urlFor('/rpc', 'https://example.test/app/rpc/?tenant=a')).toBe('https://example.test/app/rpc/math.add?tenant=a')
    expect(await urlFor('/rpc', new URL('https://example.test/api/'))).toBe('https://example.test/api/math.add')
    expect(await urlFor('/rpc', new URL('https://example.test'))).toBe('https://example.test/math.add')

    const generated = generateRpcClientFiles({...rpcClientTestSchema(), prefix: '/api/v1'})
    expect(generated.clientSource).toContain('export const rpcPrefix: string = "/api/v1"')
  })

  it('sends a query with QUERY and a command with POST, and queries with POST when asked', async () => {
    const schema = rpcClientTestSchema()
    schema.methods['user.get'].readOnly = true
    const clientModule = await loadGeneratedClient(generateRpcClientFiles(schema).clientSource)
    const requests: RecordedRequest[] = []
    const fetchImpl: FetchLike = async (input, init) => {
      requests.push(recordRequest(input, init))
      return jsonResponse(input.toString().endsWith('math.add') ? 3 : {id: 'u', name: 'n'})
    }

    const client = clientModule.createRpcClient({fetch: fetchImpl})
    await client.call('user.get', {id: 'u'})
    await client.call('math.add', {left: 1, right: 2})
    const posting = clientModule.createRpcClient({fetch: fetchImpl, queryMethod: 'POST'})
    await posting.call('user.get', {id: 'u'})
    await posting.call('math.add', {left: 1, right: 2})

    expect(requests.map((request) => [request.method, request.url])).toEqual([
      ['QUERY', '/rpc/user.get'],
      ['POST', '/rpc/math.add'],
      ['POST', '/rpc/user.get'],
      ['POST', '/rpc/math.add'],
    ])
    // A query carries its params as the body under QUERY too.
    expect(requests[0].body).toEqual({id: 'u'})
  })

  it('reads a 200 body as the result and a 204 as an empty result, and sends {} for absent params', async () => {
    const schema: RpcSchema = {
      methods: {
        'jobs.run': {params: {type: 'object'}, result: {type: 'object', properties: {}}},
      },
    }
    const clientModule = await loadGeneratedClient(generateRpcClientFiles(schema).clientSource)
    const bodies: unknown[] = []
    const seenResults: unknown[] = []
    const client = clientModule.createRpcClient({
      fetch: async (_input, init) => {
        bodies.push(JSON.parse(String(init?.body)))
        return new Response(null, {status: 204})
      },
      validateParams: false,
      validateResults: false,
      transformResult: (_method, result) => {
        seenResults.push(result)
        return result
      },
    })

    await expect(client.call('jobs.run', undefined)).resolves.toEqual({})
    // The transform sees the empty result as it sees any other.
    expect(seenResults).toEqual([{}])
    expect(bodies).toEqual([{}])

    // A success body that is not JSON breaks the wire contract.
    const broken = clientModule.createRpcClient({
      fetch: async () => new Response('<html>ok</html>', {status: 200, headers: {'Content-Type': 'text/html'}}),
      validateParams: false,
    })
    await expect(broken.call('jobs.run', {})).rejects.toMatchObject({name: 'RpcProtocolError'})
  })

  it('maps x-elarion-file nodes to native File in types and Zod schemas', () => {
    const generated = generateRpcClientFiles(fileClientTestSchema())

    // Callers never see the wire envelope: params take a File, results are a File.
    expect(generated.typesSource).toContain('file?: File')
    expect(generated.typesSource).toContain('required: File')
    expect(generated.typesSource).toContain('result: File')
    expect(generated.schemasSource).toContain('z.instanceof(File)')
  })

  it('emits no file-conversion runtime when the schema has no file payloads', () => {
    const generated = generateRpcClientFiles(rpcClientTestSchema())

    expect(generated.clientSource).not.toContain('encodeFileParams')
    expect(generated.clientSource).not.toContain('rpcParamsFilePaths')
  })

  it('converts File params to the base64 envelope and materializes file results as File', async () => {
    const generated = generateRpcClientFiles(fileClientTestSchema())
    const clientModule = await loadGeneratedFileClient(generated.clientSource)

    const upload = new File([new TextEncoder().encode('id;name')], 'clients.csv', {type: 'text/csv'})
    const extra = new File([new TextEncoder().encode('x')], 'extra.bin', {type: 'application/octet-stream'})

    let wireParams: Record<string, unknown> | undefined
    const fetchImpl: FetchLike = async (_input, init) => {
      wireParams = JSON.parse(String(init?.body)) as Record<string, unknown>
      return jsonResponse({contentType: 'application/pdf', fileName: 'report.pdf', data: btoa('pdf-bytes')})
    }

    const client = clientModule.createRpcClient({
      url: 'https://example.test/rpc',
      fetch: fetchImpl,
    })

    const result = await client.call('files.roundTrip', {
      container: 'invoices',
      required: upload,
      attachments: [extra],
    }) as File

    expect(wireParams).toMatchObject({
      container: 'invoices',
      required: {contentType: 'text/csv', fileName: 'clients.csv', data: btoa('id;name')},
    })
    expect((wireParams?.attachments as unknown[])[0]).toMatchObject({
      contentType: 'application/octet-stream',
      fileName: 'extra.bin',
      data: btoa('x'),
    })

    expect(result).toBeInstanceOf(File)
    expect(result.name).toBe('report.pdf')
    expect(result.type).toBe('application/pdf')
    expect(new TextDecoder().decode(await result.arrayBuffer())).toBe('pdf-bytes')
  })

  it('encodes File params even when params validation is disabled', async () => {
    const generated = generateRpcClientFiles(fileClientTestSchema())
    const clientModule = await loadGeneratedFileClient(generated.clientSource)

    let wireParams: Record<string, unknown> | undefined
    const fetchImpl: FetchLike = async (_input, init) => {
      wireParams = JSON.parse(String(init?.body)) as Record<string, unknown>
      return jsonResponse({contentType: 'text/plain', data: btoa('ok')})
    }

    const client = clientModule.createRpcClient({
      url: 'https://example.test/rpc',
      fetch: fetchImpl,
      validateParams: false,
      validateResults: false,
    })

    const result = await client.call('files.roundTrip', {
      container: 'invoices',
      required: new File([new TextEncoder().encode('raw')], 'raw.txt', {type: 'text/plain'}),
    }) as File

    // Conversion is independent of validation: the wire always carries the envelope, and the caller
    // always receives a File.
    expect(wireParams?.required).toMatchObject({contentType: 'text/plain', data: btoa('raw')})
    expect(result).toBeInstanceOf(File)
  })

  it('throws a transport error for an answer without a problem details body', async () => {
    const generated = generateRpcClientFiles(rpcClientTestSchema())
    const clientModule = await loadGeneratedClient(generated.clientSource)

    const unavailable = await clientModule.createRpcClient({
      url: 'https://example.test/rpc',
      fetch: async () => new Response('temporarily unavailable', {status: 503, statusText: 'Service Unavailable'}),
    }).call('math.add', {left: 1, right: 2}).catch((error: unknown) => error)
    expect(unavailable).toMatchObject({name: 'RpcTransportError', status: 503, body: 'temporarily unavailable'})
    expect(clientModule.isServiceUnavailable(unavailable)).toBe(true)
    expect(clientModule.isRetryable(unavailable)).toBe(true)

    // A proxy's HTML page is no problem; neither is a JSON array.
    const proxy = await clientModule.createRpcClient({
      fetch: async () => new Response('<html>Bad Gateway</html>', {
        status: 502, statusText: 'Bad Gateway', headers: {'Content-Type': 'text/html'},
      }),
    }).call('math.add', {left: 1, right: 2}).catch((error: unknown) => error)
    expect(proxy).toMatchObject({name: 'RpcTransportError', status: 502, body: '<html>Bad Gateway</html>'})
    expect(clientModule.isRetryable(proxy)).toBe(true)
    expect(clientModule.isServiceUnavailable(proxy)).toBe(false)

    const array = await clientModule.createRpcClient({
      fetch: async () => new Response('[]', {status: 404, statusText: 'Not Found'}),
    }).call('math.add', {left: 1, right: 2}).catch((error: unknown) => error)
    expect(array).toMatchObject({name: 'RpcTransportError', status: 404})
    expect(clientModule.isRetryable(array)).toBe(false)
  })

  it('throws an RpcError built from the status and the problem details body', async () => {
    const generated = generateRpcClientFiles(rpcClientTestSchema())
    const clientModule = await loadGeneratedClient(generated.clientSource)
    const failWith = (response: Response) => clientModule.createRpcClient({
      url: 'https://example.test/rpc',
      fetch: async () => response,
    }).call('user.get', {id: '1'}).catch((error: unknown) => error as RpcErrorForTests)

    // The code, data and message from the body; the status and the kind from the status.
    expect(await failWith(problemResponse(404, {
      type: 'https://tools.ietf.org/html/rfc9110#section-15.5.5',
      title: 'Not Found',
      detail: 'No user 1.',
      code: 'user.missing',
      data: {id: '1'},
    }, 'Not Found'))).toMatchObject({
      name: 'RpcError',
      status: 404,
      code: 'user.missing',
      message: 'No user 1.',
      data: {id: '1'},
      kind: 'not_found',
      isNotFound: true,
      isConflict: false,
      reference: undefined,
    })

    // Without a code, the status names it; without a detail, the title, then the status text, is the message.
    expect(await failWith(problemResponse(403, {title: 'Forbidden'}))).toMatchObject({
      code: 'forbidden', kind: 'forbidden', message: 'Forbidden', isForbidden: true,
    })
    expect(await failWith(problemResponse(401, {}, 'Unauthorized'))).toMatchObject({
      code: 'unauthorized', kind: 'unauthorized', message: 'Unauthorized', isUnauthorized: true,
    })
    expect(await failWith(problemResponse(422, {code: 'user.locked', detail: 'Locked.'}))).toMatchObject({
      code: 'user.locked', kind: 'business_rule', isBusinessRule: true,
    })
    expect(await failWith(problemResponse(409, {code: 'user.renamed'}))).toMatchObject({
      code: 'user.renamed', kind: 'conflict', isConflict: true, isDecisionRequired: false,
    })
    // Spec 0137, FR-020
    expect(await failWith(problemResponse(429, {code: 'mail.too_many', data: {retryAfterSeconds: 12}}))).toMatchObject({
      code: 'mail.too_many', kind: 'rate_limited', isRateLimited: true, data: {retryAfterSeconds: 12},
    })
    // 409 answers a decision too; the code decides.
    expect(await failWith(problemResponse(409, {code: 'decision_required'}))).toMatchObject({
      kind: 'decision_required', isDecisionRequired: true, isConflict: false,
    })
    // An unexpected error carries its support reference; any status the mapping does not name is internal.
    const internal = await failWith(problemResponse(500, {
      title: 'An unexpected error occurred.', code: 'internal', reference: 'abc123',
    }))
    expect(internal).toMatchObject({
      status: 500, code: 'internal', kind: 'internal', isInternal: true, reference: 'abc123',
      message: 'An unexpected error occurred.',
    })
    expect(clientModule.isRetryable(internal)).toBe(true)
    expect(await failWith(problemResponse(418, {}))).toMatchObject({code: 'internal', kind: 'internal', message: 'HTTP 418'})

    // A 503 with a problem body is still an unavailable service.
    const maintenance = await failWith(problemResponse(503, {title: 'Maintenance'}))
    expect(maintenance).toMatchObject({name: 'RpcError', status: 503})
    expect(clientModule.isServiceUnavailable(maintenance)).toBe(true)
    expect(clientModule.isServiceUnavailable(new Error('mapped', {cause: maintenance}))).toBe(true)
    expect(clientModule.isRetryable(maintenance)).toBe(true)
  })

  it('turns a validation problem\'s errors into the field errors of the validation data', async () => {
    const generated = generateRpcClientFiles(rpcClientTestSchema())
    const clientModule = await loadGeneratedClient(generated.clientSource)
    const client = clientModule.createRpcClient({
      fetch: async () => problemResponse(400, {
        title: 'One or more validation errors occurred.',
        code: 'validation',
        errors: {
          left: ['Left must be positive.', 'Left must be even.'],
          'lines[1].name': ['Name is required.'],
          '': ['Left and right must differ.'],
        },
      }, 'Bad Request'),
    })

    const error = await client.call('math.add', {left: 1, right: 2}).catch((caught: unknown) => caught) as RpcErrorForTests
    expect(error).toMatchObject({
      name: 'RpcError',
      status: 400,
      code: 'validation',
      kind: 'validation',
      isValidation: true,
      message: 'One or more validation errors occurred.',
    })
    // The shape of the server's ValidationErrorData: every message in order, and the map by field path.
    expect(error.data).toEqual({
      errors: ['Left must be positive.', 'Left must be even.', 'Name is required.', 'Left and right must differ.'],
      fieldErrors: {
        left: ['Left must be positive.', 'Left must be even.'],
        'lines[1].name': ['Name is required.'],
        '': ['Left and right must differ.'],
      },
    })
    expect(clientModule.isRetryable(error)).toBe(false)
  })

  it('types declared errors per method and exposes them as discriminated RpcError variants', () => {
    const schema = rpcClientTestSchema()
    schema.methods['math.add'].errors = {
      'math.overflow': {kind: 'business_rule', data: {type: 'object', properties: {limit: {type: 'integer'}}, required: ['limit']}},
      not_found: {kind: 'not_found'},
    }
    const generated = generateRpcClientFiles(schema)

    expect(generated.typesSource).toContain('errors: {')
    expect(generated.typesSource).toContain('"math.overflow": { kind: "business_rule"; data: {')
    expect(generated.typesSource).toContain('"not_found": { kind: "not_found"; data: undefined }')
    expect(generated.typesSource).toContain('errors: {}')
    expect(generated.schemasSource).toContain('export const rpcErrorDataSchemas = {')
    expect(generated.schemasSource).toContain('"math.overflow":')
    expect(generated.clientSource).toContain('export type RpcMethodError<M extends RpcMethod>')
    expect(generated.clientSource).toContain('const rpcErrorKinds')
    expect(generated.clientSource).toContain('"math.add":{"math.overflow":"business_rule","not_found":"not_found"}')
  })

  it('reads the kind of a declared code from the schema, validates declared payloads and narrows by code', async () => {
    const schema = rpcClientTestSchema()
    schema.methods['math.add'].errors = {
      'math.overflow': {kind: 'business_rule', data: {type: 'object', properties: {limit: {type: 'integer'}}, required: ['limit']}},
      'math.confirm': {kind: 'decision_required'},
      'math.stale': {kind: 'conflict'},
    }
    const generated = generateRpcClientFiles(schema)
    const clientModule = await loadGeneratedClient(generated.clientSource) as GeneratedClientModule & {
      isRpcMethodError(method: string, error: unknown): boolean
    }
    const respond = (status: number, problem: Record<string, unknown>) => clientModule.createRpcClient({
      url: 'https://example.test/rpc',
      fetch: async () => problemResponse(status, problem),
    }).call('math.add', {left: 1, right: 2}).catch((error: unknown) => error as RpcErrorForTests)

    const overflow = await respond(422, {detail: 'too big', code: 'math.overflow', data: {limit: 5}})
    expect(overflow).toMatchObject({code: 'math.overflow', status: 422, data: {limit: 5}, isBusinessRule: true})
    expect(clientModule.isRpcMethodError('math.add', overflow)).toBe(true)
    expect(clientModule.isRpcMethodError('user.get', overflow)).toBe(false)

    // Both answer 409: the declared kind tells the decision from the conflict.
    expect(await respond(409, {code: 'math.confirm'})).toMatchObject({kind: 'decision_required', isDecisionRequired: true})
    expect(await respond(409, {code: 'math.stale'})).toMatchObject({kind: 'conflict', isConflict: true})
    // A code the method does not declare takes the kind of the status.
    const undeclared = await respond(409, {code: 'math.other'})
    expect(undeclared).toMatchObject({kind: 'conflict'})
    expect(clientModule.isRpcMethodError('math.add', undeclared)).toBe(false)
    expect(clientModule.isRpcMethodError('math.add', await respond(409, {code: 'constructor'}))).toBe(false)

    // A payload that violates the declared contract is a protocol failure, never a silently mistyped error.
    await expect(respond(422, {code: 'math.overflow', data: {limit: 'x'}})).resolves.toMatchObject({name: 'RpcProtocolError'})
  })

  it('builds an RpcError directly from a status, defaulting the code and the kind from it', async () => {
    const generated = generateRpcClientFiles(rpcClientTestSchema())
    const {RpcError} = await loadGeneratedClient(generated.clientSource)

    for (const [status, kind, getter] of [
      [400, 'validation', 'isValidation'],
      [401, 'unauthorized', 'isUnauthorized'],
      [403, 'forbidden', 'isForbidden'],
      [404, 'not_found', 'isNotFound'],
      [409, 'conflict', 'isConflict'],
      [422, 'business_rule', 'isBusinessRule'],
      [500, 'internal', 'isInternal'],
    ] as const) {
      const error = new RpcError(status, 'boom')
      expect(error).toMatchObject({status, code: kind, kind, data: undefined, reference: undefined})
      expect(error[getter]).toBe(true)
    }
    expect(new RpcError(409, 'Decide.', {code: 'math.big_sum', kind: 'decision_required'}).isDecisionRequired).toBe(true)
    expect(new RpcError(409, 'Decide.', {code: 'decision_required'}).isDecisionRequired).toBe(true)

    // The JSON-RPC shapes are gone.
    const removed = generated.clientSource
    for (const name of ['rpcCode', 'ElarionErrorCodes', 'isInvalidParams', 'isInternalError', 'isMethodNotFound',
      'isParseError', 'isInvalidRequest', "'2.0'", '_meta', 'idGenerator', 'batch', 'BatchItem', '$request']) {
      expect(removed).not.toContain(name)
    }
  })

  it('emits normalized per-method requirements, read-only flags and tags as rpcMethodInfo', async () => {
    const schema = rpcClientTestSchema()
    schema.methods['math.add'].readOnly = true
    schema.methods['math.add'].idempotent = true
    schema.methods['math.add'].tags = {viewAs: 'refused', timeout: '180s'}
    schema.methods['math.add'].requires = {
      authenticated: true,
      permissions: ['math.write', 'math.import'],
      roles: ['Clerk'],
      serverChecks: true,
    }
    schema.methods['user.get'].requires = {anonymous: true}
    const generated = generateRpcClientFiles(schema)
    const clientModule = await loadGeneratedClient(generated.clientSource) as unknown as {
      rpcMethodInfo: Record<string, unknown>
    }

    expect(clientModule.rpcMethodInfo).toEqual({
      'math.add': {
        readOnly: true,
        idempotent: true,
        requires: {
          anonymous: false,
          authenticated: true,
          permissions: ['math.import', 'math.write'],
          roles: ['Clerk'],
          serverChecks: true,
        },
        tags: {timeout: '180s', viewAs: 'refused'},
      },
      'user.get': {
        readOnly: false,
        idempotent: false,
        requires: {anonymous: true, authenticated: false, permissions: [], roles: [], serverChecks: false},
        tags: {},
      },
    })
    // Deterministic key order in the emitted literal, so regenerating an unchanged schema is a no-op.
    expect(generated.clientSource).toContain('"tags":{"timeout":"180s","viewAs":"refused"}')
  })

  it('derives resources from the method name and invalidates the queries a command writes (ADR-0124)', async () => {
    const generated = generateRpcClientFiles(invalidationTestSchema())
    const clientModule = await loadGeneratedClient(generated.clientSource) as unknown as {
      rpcMethodResources: Record<string, readonly string[]>
      queriesInvalidatedBy(method: string): readonly string[]
      invalidationKeys(method: string, options?: { invalidate?: boolean; also?: readonly (readonly unknown[])[] }): unknown[][]
    }

    expect(clientModule.rpcMethodResources).toEqual({
      'invoices.finalise': ['billing.accounts', 'invoices', 'notifications'],
      'invoices.get': ['invoices'],
      'invoices.list': ['invoices'],
      'invoices.rename': ['invoices'],
      'notifications.list': ['invoices.approvals', 'notifications'],
      'ping': [],
      'reports.render': [],
    })
    // A declared write reaches its readers; the default prefix reaches every query of the same prefix.
    expect(clientModule.queriesInvalidatedBy('invoices.finalise')).toEqual(['invoices.get', 'invoices.list', 'notifications.list'])
    expect(clientModule.queriesInvalidatedBy('invoices.rename')).toEqual(['invoices.get', 'invoices.list'])
    // A query writes nothing; a command that opted out of its name's resource and declares none invalidates nothing.
    expect(clientModule.queriesInvalidatedBy('invoices.list')).toEqual([])
    expect(clientModule.queriesInvalidatedBy('reports.render')).toEqual([])
    expect(clientModule.invalidationKeys('invoices.rename')).toEqual([['invoices.get'], ['invoices.list']])
    expect(clientModule.invalidationKeys('invoices.rename', {invalidate: false, also: [['invoices.get', {id: '1'}]]}))
      .toEqual([['invoices.get', {id: '1'}]])
    expect(clientModule.invalidationKeys('invoices.rename', {also: [['custom']]}))
      .toEqual([['invoices.get'], ['invoices.list'], ['custom']])
    expect(generated.clientSource).toContain(
      'export type RpcResource = "billing.accounts" | "invoices" | "invoices.approvals" | "notifications"')
  })

  it('types resources as a union and the invalidation helpers by method under NodeNext', () => {
    const generated = generateRpcClientFiles(invalidationTestSchema())
    const usage = [
      "import { invalidationKeys, queriesInvalidatedBy, rpcMethodResources, type RpcResource } from './rpc-client.js'",
      '',
      "const resource: RpcResource = 'notifications'",
      "const stale: readonly ('invoices.get' | 'invoices.list' | 'invoices.finalise' | 'invoices.rename' | 'notifications.list' | 'ping' | 'reports.render')[] = queriesInvalidatedBy('invoices.finalise')",
      "const keys: (readonly unknown[])[] = invalidationKeys('invoices.rename', { also: [['x']] })",
      "const read: readonly RpcResource[] = rpcMethodResources['invoices.list']",
      '// @ts-expect-error -- not a resource of the schema',
      "const typo: RpcResource = 'notification'",
      '// @ts-expect-error -- not a method of the schema',
      "queriesInvalidatedBy('invoices.delete')",
      'export { resource, stale, keys, read, typo }',
      '',
    ].join('\n')
    const schemasStub = [
      'export const rpcParamsSchemas: Record<string, any> = {}',
      'export const rpcResultSchemas: Record<string, any> = {}',
      'export const rpcErrorDataSchemas: Record<string, Record<string, any>> = {}',
      '',
    ].join('\n')

    expect(typeCheck({
      'rpc-types.ts': generated.typesSource,
      'rpc-client.ts': generated.clientSource,
      'rpc-schemas.ts': schemasStub,
      'usage.ts': usage,
    })).toEqual([])
  })

  it('requires a params member that is required and nullable ([PresenceRequired]) under NodeNext', () => {
    const schema = {
      methods: {
        'cylinders.update': {
          params: {
            type: 'object',
            properties: {
              id: {type: 'string', format: 'uuid'},
              lengthMm: {type: ['number', 'null'], multipleOf: 0.1},
              decisions: {type: ['array', 'null'], items: {type: 'string'}},
            },
            required: ['id', 'lengthMm'],
          },
          result: {type: 'object', properties: {lengthMm: {type: ['number', 'null']}}},
        },
      },
    } satisfies RpcSchema
    const generated = generateRpcClientFiles(schema)
    const usage = [
      "import type { RpcMethods } from './rpc-types.js'",
      '',
      "type Params = RpcMethods['cylinders.update']['params']",
      "const cleared: Params = { id: 'a', lengthMm: null }",
      "const set: Params = { id: 'a', lengthMm: 30.5, decisions: null }",
      '// @ts-expect-error -- a caller must send lengthMm, null or not',
      "const omitted: Params = { id: 'a' }",
      '// @ts-expect-error -- undefined would be dropped from the JSON',
      "const undefinedLength: Params = { id: 'a', lengthMm: undefined }",
      "const result: RpcMethods['cylinders.update']['result'] = {}",
      'export { cleared, set, omitted, undefinedLength, result }',
      '',
    ].join('\n')

    expect(generated.schemasSource).toContain('lengthMm: z.number().multipleOf(0.1).nullable(),')
    expect(typeCheck({'rpc-types.ts': generated.typesSource, 'usage.ts': usage})).toEqual([])
  })

  it('types RpcResource as never when no method has a resource', () => {
    const schema: RpcSchema = {methods: {ping: {params: {type: 'object'}, result: {type: 'string'}}}}

    expect(generateRpcClientFiles(schema).clientSource).toContain('export type RpcResource = never')
  })

  it('carries permissions with alternatives in rpcMethodInfo in their order, only for a method that declares one', () => {
    const schema = rpcClientTestSchema()
    schema.methods['math.add'].requires = {
      authenticated: true,
      anyOfPermissions: [['costTypes.read', 'supplierInvoices.read', 'settings.read']],
    }
    schema.methods['user.get'].requires = {authenticated: true}
    const {clientSource} = generateRpcClientFiles(schema)

    expect(clientSource).toContain(
      '"math.add": {"readOnly":false,"idempotent":false,"requires":{"anonymous":false,"authenticated":true,"permissions":[],'
      + '"anyOfPermissions":[["costTypes.read","supplierInvoices.read","settings.read"]],"roles":[],"serverChecks":false}')
    expect(clientSource).toContain(
      '"user.get": {"readOnly":false,"idempotent":false,"requires":{"anonymous":false,"authenticated":true,'
      + '"permissions":[],"roles":[],"serverChecks":false},"tags":{}},')
  })

  it('carries member-scoped permissions in rpcMethodInfo only for a method that declares one', async () => {
    const schema = rpcClientTestSchema()
    schema.methods['math.add'].requires = {
      authenticated: true,
      memberPermissions: [
        {member: ['kind'], permissions: {tenant: 'tenants.read', property: 'properties.read'}, anyOf: ['settings.write', 'settings.read']},
        {member: ['owner', 'kind'], permissions: {property: 'properties.write'}},
      ],
    }
    schema.methods['user.get'].requires = {authenticated: true}
    const generated = generateRpcClientFiles(schema)
    const clientModule = await loadGeneratedClient(generated.clientSource) as unknown as {
      rpcMethodInfo: Record<string, {requires: Record<string, unknown>}>
    }

    expect(clientModule.rpcMethodInfo['math.add'].requires).toEqual({
      anonymous: false,
      authenticated: true,
      permissions: [],
      roles: [],
      memberPermissions: [
        {member: ['kind'], permissions: {property: 'properties.read', tenant: 'tenants.read'}, anyOf: ['settings.read', 'settings.write']},
        {member: ['owner', 'kind'], permissions: {property: 'properties.write'}, anyOf: []},
      ],
      serverChecks: false,
    })
    expect(generated.clientSource).toContain(
      '"memberPermissions":[{"member":["kind"],"permissions":{"property":"properties.read","tenant":"tenants.read"},'
      + '"anyOf":["settings.read","settings.write"]}')
    expect(generated.clientSource).toContain(
      '"user.get": {"readOnly":false,"idempotent":false,"requires":{"anonymous":false,"authenticated":true,'
      + '"permissions":[],"roles":[],"serverChecks":false},"tags":{}},')
  })

  it('types declared decisions and emits withDecisions only when a method declares one', () => {
    const generated = generateRpcClientFiles(decisionTestSchema())
    const without = generateRpcClientFiles(rpcClientTestSchema())

    expect(generated.typesSource).toMatch(
      /"math\.big_sum": \{ kind: "decision_required"; data: \{\s*limit: number\s*\}; options: "confirm"; perItem: false \}/)
    expect(generated.typesSource).toContain(
      '"math.per_item": { kind: "decision_required"; data: undefined; options: "keep" | "drop"; perItem: true }')
    expect(generated.clientSource).toContain('export async function withDecisions<M extends RpcDecidingMethod>(')
    expect(generated.clientSource).toContain('  client: RpcClient | RpcCall<M>,')
    expect(generated.clientSource).toContain(
      'export function decisionQuestion<M extends RpcDecidingMethod>(method: M, error: unknown): RpcMethodDecision<M> | undefined {')
    expect(generated.clientSource).toContain('export function answerDecision<')
    expect(generated.clientSource).toContain('export type RpcMethodDecisionAnswer<M extends RpcMethod> = RpcDecisionAnswerOf<RpcMethodDecision<M>>')
    expect(generated.clientSource).toContain(
      'const rpcDecisions: Partial<Record<RpcMethod, Readonly<Record<string, { readonly options: readonly string[]; readonly perItem: boolean }>>>> = '
      + '{"math.add":{"math.big_sum":{"options":["confirm"],"perItem":false},"math.per_item":{"options":["keep","drop"],"perItem":true}}}')
    for (const name of ['withDecisions', 'rpcDecisions', 'decisionQuestion', 'answerDecision', 'RpcCall<']) {
      expect(without.clientSource).not.toContain(name)
    }
  })

  it('types the decisions member with the declared codes and options the server narrowed it to', () => {
    const generated = generateRpcClientFiles(decisionTestSchema())

    expect(generated.typesSource).toMatch(
      /decisions\?: \(\{\s*code: "math\.big_sum"\s*option\?: "confirm"\s*\} \| \{\s*code: "math\.per_item"\s*item: string\s*option: "keep" \| "drop"\s*\}\)\[\] \| null \| undefined/)
    expect(generated.schemasSource).toMatch(
      /decisions: z\.array\(z\.union\(\[z\.strictObject\(\{\s*code: z\.enum\(\["math\.big_sum"\]\),\s*option: z\.enum\(\["confirm"\]\)\.optional\(\),/)
  })

  it('type-checks the decision primitives against the narrowed decisions member under NodeNext', () => {
    const generated = generateRpcClientFiles(decisionTestSchema())
    const usage = [
      "import { answerDecision, createRpcClient, decisionQuestion, withDecisions } from './rpc-client.js'",
      "import type { RpcMethod, RpcMethodDecision, RpcMethodDecisionAnswer, RpcParams, RpcResult } from './rpc-client.js'",
      '',
      "const client = createRpcClient({ url: 'https://example.test/rpc' })",
      'async function seam<M extends RpcMethod>(method: M, params: RpcParams<M>): Promise<RpcResult<M>> {',
      "  try { return await client.call(method, params) } catch (error) { throw new Error('localized', { cause: error }) }",
      '}',
      '',
      'export async function run(error: unknown): Promise<number> {',
      "  let params: RpcParams<'math.add'> = { left: 1, right: 2 }",
      "  const question = decisionQuestion('math.add', error)",
      '  if (question === undefined) return 0',
      "  if (question.code === 'math.per_item') {",
      "    params = { ...params, decisions: answerDecision(params.decisions, question, { 'line-1': 'drop' }) }",
      '    // @ts-expect-error an option the decision does not declare',
      "    answerDecision(params.decisions, question, { 'line-1': 'maybe' })",
      '  } else {',
      '    const limit: number = question.data.limit',
      "    params = { ...params, decisions: answerDecision(undefined, question, 'confirm') }",
      '    void limit',
      '  }',
      "  const pending: RpcMethodDecision<'math.add'> = question",
      "  const answers: RpcMethodDecisionAnswer<'math.add'>[] = answerDecision([], pending, 'confirm')",
      "  params = { ...params, decisions: [...answers, { code: 'math.big_sum' }] }",
      '  // @ts-expect-error a code the method does not declare',
      "  params = { ...params, decisions: [{ code: 'math.unknown' }] }",
      "  const viaSeam: number = await withDecisions(seam, 'math.add', params, () => 'confirm')",
      "  const viaClient: number = await withDecisions(client, 'math.add', params, () => undefined)",
      '  // @ts-expect-error a method that declares no decision',
      "  decisionQuestion('user.get', error)",
      '  return viaSeam + viaClient',
      '}',
      '',
    ].join('\n')
    // The Zod schemas are not under test here, and zod is no dependency of this package: a stub stands in.
    const schemasStub = [
      'export const rpcParamsSchemas: Record<string, any> = {}',
      'export const rpcResultSchemas: Record<string, any> = {}',
      'export const rpcErrorDataSchemas: Record<string, Record<string, any>> = {}',
      '',
    ].join('\n')

    const diagnostics = typeCheck({
      'rpc-types.ts': generated.typesSource,
      'rpc-client.ts': generated.clientSource,
      'rpc-schemas.ts': schemasStub,
      'usage.ts': usage,
    })

    expect(diagnostics).toEqual([])
  })

  it('recognises a declared question and builds the answers for a resend', async () => {
    const generated = generateRpcClientFiles(decisionTestSchema())
    const clientModule = await loadGeneratedClient(generated.clientSource) as unknown as GeneratedClientModule & {
      decisionQuestion(method: string, error: unknown): {
        code: string; message: string; options: readonly string[]; perItem: boolean; data: unknown; error: unknown
      } | undefined
      answerDecision(decisions: unknown, question: unknown, answer: unknown): unknown[]
    }
    const {RpcError, decisionQuestion, answerDecision} = clientModule
    const decision = 'decision_required'
    const bigSum = new RpcError(409, 'That is a big sum.', {code: 'math.big_sum', data: {limit: 10}, kind: decision})
    const perItem = new RpcError(409, 'Keep these lines?', {code: 'math.per_item', kind: decision})

    const question = decisionQuestion('math.add', bigSum)
    expect(question).toEqual({
      code: 'math.big_sum', message: 'That is a big sum.', options: ['confirm'], perItem: false, data: {limit: 10}, error: bigSum,
    })
    // An application seam that wraps the error keeps it as the cause.
    expect(decisionQuestion('math.add', new Error('localized', {cause: new Error('wrapped', {cause: bigSum})}))?.error)
      .toBe(bigSum)
    // Not a declared question: another method, an undeclared code, another kind, or no RpcError at all.
    expect(decisionQuestion('user.get', bigSum)).toBeUndefined()
    expect(decisionQuestion('math.add', new RpcError(409, '?', {code: 'math.other', kind: decision}))).toBeUndefined()
    expect(decisionQuestion('math.add', new RpcError(409, '?', {code: 'constructor', kind: decision}))).toBeUndefined()
    expect(decisionQuestion('math.add', new RpcError(409, '?', {code: 'math.big_sum'}))).toBeUndefined()
    expect(decisionQuestion('math.add', new Error('offline'))).toBeUndefined()
    expect(decisionQuestion('math.add', 'math.big_sum')).toBeUndefined()

    const confirmed = answerDecision(undefined, question, 'confirm')
    expect(confirmed).toEqual([{code: 'math.big_sum', option: 'confirm'}])
    const lines = answerDecision(
      [...confirmed, {code: 'math.per_item', item: 'line-1', option: 'keep'}, {code: 'math.per_item', item: 'line-3', option: 'keep'}],
      decisionQuestion('math.add', perItem),
      {'line-1': 'drop', 'line-2': 'keep'})
    // A new answer replaces the earlier one for the same code and item; every other answer stays.
    expect(lines).toEqual([
      {code: 'math.big_sum', option: 'confirm'},
      {code: 'math.per_item', item: 'line-3', option: 'keep'},
      {code: 'math.per_item', item: 'line-1', option: 'drop'},
      {code: 'math.per_item', item: 'line-2', option: 'keep'},
    ])
    expect(answerDecision(lines, question, 'confirm')).toEqual([...lines.slice(1), {code: 'math.big_sum', option: 'confirm'}])
  })

  it('runs withDecisions over an application call function instead of the client', async () => {
    const generated = generateRpcClientFiles(decisionTestSchema())
    const clientModule = await loadGeneratedClient(generated.clientSource) as unknown as GeneratedClientModule & {
      withDecisions(
        client: unknown, method: string, params: unknown, ask: (question: { code: string }) => unknown
      ): Promise<unknown>
    }
    const client = clientModule.createRpcClient({
      url: 'https://example.test/rpc',
      fetch: async (_input, init) => {
        const params = JSON.parse(String(init?.body)) as { decisions?: { code: string }[] }
        return (params.decisions ?? []).some((d) => d.code === 'math.big_sum')
          ? jsonResponse(42)
          : problemResponse(409, {detail: 'That is a big sum.', code: 'math.big_sum', data: {limit: 10}})
      },
      validateParams: false,
      validateResults: false,
    })
    // The application's seam: its own error, with the RpcError as the cause, and no request options.
    const calls: string[] = []
    const seam = async (method: string, params: unknown) => {
      calls.push(method)
      try {
        return await client.call(method, params)
      } catch (error) {
        throw new Error('Localized failure', {cause: error})
      }
    }

    expect(await clientModule.withDecisions(seam, 'math.add', {left: 30, right: 12}, () => 'confirm')).toBe(42)
    expect(calls).toEqual(['math.add', 'math.add'])
    // Cancelling throws RpcDecisionCancelledError, with the seam's own error as its cause.
    const cancelled = await clientModule.withDecisions(seam, 'math.add', {left: 1, right: 2}, () => undefined)
      .catch((error: unknown) => error)
    expect(cancelled).toMatchObject({name: 'RpcDecisionCancelledError', question: {code: 'math.big_sum'}})
    expect((cancelled as Error).cause).toMatchObject({message: 'Localized failure'})
  })

  it('asks the application for a declared decision and resends with the answer', async () => {
    const generated = generateRpcClientFiles(decisionTestSchema())
    const clientModule = await loadGeneratedClient(generated.clientSource) as unknown as GeneratedClientModule & {
      withDecisions(
        client: unknown, method: string, params: unknown,
        ask: (question: { code: string; options: readonly string[]; perItem: boolean; data: unknown }) => unknown,
        options?: { maxQuestions?: number }
      ): Promise<unknown>
    }
    const sent: unknown[] = []
    const client = clientModule.createRpcClient({
      url: 'https://example.test/rpc',
      fetch: async (_input, init) => {
        const params = JSON.parse(String(init?.body)) as { decisions?: { code: string; item?: string; option: string }[] }
        sent.push(params.decisions)
        const decisions = params.decisions ?? []
        // Both decisions answer 409, like a conflict: the kinds the method declares tell them apart.
        if (!decisions.some((d) => d.code === 'math.big_sum')) {
          return problemResponse(409, {detail: 'That is a big sum.', code: 'math.big_sum', data: {limit: 10}})
        }
        if (!decisions.some((d) => d.code === 'math.per_item' && d.item === 'line-2')) {
          return problemResponse(409, {detail: 'Keep these lines?', code: 'math.per_item'})
        }
        return jsonResponse(42)
      },
      validateParams: false,
      validateResults: false,
    })
    const questions: { code: string; options: readonly string[]; perItem: boolean; data: unknown }[] = []

    const result = await clientModule.withDecisions(client, 'math.add', {left: 30, right: 12}, (question) => {
      questions.push(question)
      return question.perItem ? {'line-1': 'keep', 'line-2': 'drop'} : 'confirm'
    })

    expect(result).toBe(42)
    expect(questions.map((q) => [q.code, q.options, q.perItem, q.data])).toEqual([
      ['math.big_sum', ['confirm'], false, {limit: 10}],
      ['math.per_item', ['keep', 'drop'], true, undefined],
    ])
    // The first call sends the params as given: no empty decisions list.
    expect(sent).toEqual([
      undefined,
      [{code: 'math.big_sum', option: 'confirm'}],
      [
        {code: 'math.big_sum', option: 'confirm'},
        {code: 'math.per_item', item: 'line-1', option: 'keep'},
        {code: 'math.per_item', item: 'line-2', option: 'drop'},
      ],
    ])

    // A cancelled question throws RpcDecisionCancelledError (the decision error is its cause), so a caller tells a
    // cancel from a failure; an undeclared one is never asked.
    const cancelled = await clientModule.withDecisions(client, 'math.add', {left: 1, right: 2}, () => undefined)
      .catch((error: unknown) => error)
    expect(cancelled).toMatchObject({name: 'RpcDecisionCancelledError', question: {code: 'math.big_sum'}})
    expect((cancelled as Error).cause).toMatchObject({code: 'math.big_sum', isDecisionRequired: true})
  })

  it('aborts a request after its timeout with RpcTimeoutError, honouring the timeout tag and per-call overrides', async () => {
    const schema = rpcClientTestSchema()
    schema.methods['user.get'] = {...schema.methods['user.get'], tags: {timeout: '150ms'}}
    const generated = generateRpcClientFiles(schema)
    const clientModule = await loadGeneratedClient(generated.clientSource) as unknown as {
      createRpcClient(options: Record<string, unknown>): {
        call(method: string, params: unknown, options?: Record<string, unknown>): Promise<unknown>
      }
      isRetryable(error: unknown): boolean
    }
    const waited: number[] = []
    // A server that answers only when the request is aborted, after recording how long it waited.
    const hanging: FetchLike = (_input, init) => new Promise((_resolve, reject) => {
      const started = Date.now()
      const abort = () => {
        waited.push(Date.now() - started)
        reject(init?.signal?.reason ?? new Error('aborted'))
      }
      // Like fetch, an already aborted signal rejects at once.
      if (init?.signal?.aborted) abort()
      else init?.signal?.addEventListener('abort', abort)
    })
    const client = clientModule.createRpcClient({
      url: 'https://example.test/rpc', fetch: hanging, timeoutMs: 40, validateParams: false, validateResults: false,
    })

    const timedOut = await client.call('math.add', {left: 1, right: 2}).catch((error: unknown) => error)
    expect(timedOut).toMatchObject({name: 'RpcTimeoutError', timeoutMs: 40, method: 'math.add'})
    expect(clientModule.isRetryable(timedOut)).toBe(true)

    // The method's timeout tag wins over the client's default.
    expect(await client.call('user.get', {id: '1'}).catch((error: unknown) => error))
      .toMatchObject({name: 'RpcTimeoutError', timeoutMs: 150})

    // A per-call timeout wins over both; the caller's own abort is not a timeout.
    expect(await client.call('user.get', {id: '1'}, {timeoutMs: 20}).catch((error: unknown) => error))
      .toMatchObject({name: 'RpcTimeoutError', timeoutMs: 20})
    const cancel = new AbortController()
    const cancelled = client.call('math.add', {left: 1, right: 2}, {signal: cancel.signal, timeoutMs: false})
      .catch((error: unknown) => error)
    cancel.abort()
    const cancelError = await cancelled
    expect(cancelError).not.toMatchObject({name: 'RpcTimeoutError'})
    expect(clientModule.isRetryable(cancelError)).toBe(false)
    expect(waited.length).toBe(4)
  })

  // The same cases drive the ELRPC013 analyzer (ClientTagAnalyzerTests), so the build refuses exactly the values this
  // client would ignore.
  it('reads exactly the timeout tags of the shared cases, and ignores the rest for the default', async () => {
    const cases = JSON.parse(readFileSync(new URL('./timeout-tag-cases.json', import.meta.url), 'utf-8')) as {
      valid: { value: string; milliseconds: number }[]
      invalid: string[]
    }
    const defaultTimeout = 4321
    const timerDelay = async (tag: string): Promise<number | undefined> => {
      const schema = rpcClientTestSchema()
      schema.methods['user.get'] = {...schema.methods['user.get'], tags: {timeout: tag}}
      const clientModule = await loadGeneratedClient(generateRpcClientFiles(schema).clientSource) as unknown as {
        createRpcClient(options: Record<string, unknown>): { call(method: string, params: unknown): Promise<unknown> }
      }
      const client = clientModule.createRpcClient({
        url: 'https://example.test/rpc',
        timeoutMs: defaultTimeout,
        validateParams: false,
        validateResults: false,
        fetch: async () => jsonResponse({id: '1', name: 'Ada'}),
      })
      const timers = vi.spyOn(globalThis, 'setTimeout')
      try {
        await client.call('user.get', {id: '1'})
        return timers.mock.calls.at(-1)?.[1]
      } finally {
        timers.mockRestore()
      }
    }

    for (const {value, milliseconds} of cases.valid) {
      expect(await timerDelay(value), JSON.stringify(value)).toBe(milliseconds)
    }
    for (const value of cases.invalid) {
      expect(await timerDelay(value), JSON.stringify(value)).toBe(defaultTimeout)
    }
  })

  it('maps every thrown error through mapError, keeping the original reachable as the cause', async () => {
    const generated = generateRpcClientFiles(rpcClientTestSchema())
    const clientModule = await loadGeneratedClient(generated.clientSource) as unknown as {
      createRpcClient(options: Record<string, unknown>): {
        call(method: string, params: unknown): Promise<unknown>
      }
      isRetryable(error: unknown): boolean
    }
    const contexts: unknown[] = []
    const client = clientModule.createRpcClient({
      url: 'https://example.test/rpc',
      fetch: async (input: RequestInfo | URL) => input.toString().endsWith('/math.add')
        ? new Response('busy', {status: 503, statusText: 'Service Unavailable'})
        : problemResponse(404, {detail: 'No such user.', code: 'not_found'}),
      validateResults: false,
      mapError: (error: unknown, context: unknown) => {
        contexts.push(context)
        return new Error('Nicht gefunden.', {cause: error})
      },
    })

    const mapped = await client.call('user.get', {id: '1'}).catch((error: unknown) => error) as Error
    expect(mapped.message).toBe('Nicht gefunden.')
    expect(mapped.cause).toMatchObject({code: 'not_found', isNotFound: true})
    // A decided answer is final, also through the mapped error's cause.
    expect(clientModule.isRetryable(mapped)).toBe(false)

    const unavailable = await client.call('math.add', {left: 1, right: 2}).catch((error: unknown) => error) as Error
    expect(unavailable.cause).toMatchObject({name: 'RpcTransportError', status: 503})
    expect(clientModule.isRetryable(unavailable)).toBe(true)
    expect(contexts).toEqual([{methods: ['user.get']}, {methods: ['math.add']}])
  })

  it('tells retryable failures from final ones', async () => {
    const generated = generateRpcClientFiles(rpcClientTestSchema())
    const clientModule = await loadGeneratedClient(generated.clientSource)
    const {isRetryable, RpcError, RpcTransportError, RpcProtocolError} = clientModule

    expect(isRetryable(new RpcError(500, 'Internal error', {code: 'internal'}))).toBe(true)
    expect(isRetryable(new RpcError(409, 'Busy', {code: 'idempotency.in_progress'}))).toBe(true)
    expect(isRetryable(new RpcError(409, 'Lost', {code: 'concurrency.contended'}))).toBe(true)
    expect(isRetryable(new RpcError(409, 'In use', {code: 'concurrency.locked'}))).toBe(true)
    // A problem with a status a retry can clear, whatever its code.
    expect(isRetryable(new RpcError(429, 'Slow down', {code: 'rate_limited'}))).toBe(true)
    expect(isRetryable(new RpcError(503, 'Maintenance', {code: 'unavailable'}))).toBe(true)
    expect(isRetryable(new TypeError('Failed to fetch'))).toBe(true)
    expect(isRetryable(new RpcTransportError(502, 'Bad Gateway', ''))).toBe(true)
    expect(isRetryable(new RpcTransportError(429, 'Too Many Requests', ''))).toBe(true)

    for (const [status, code] of [
      [400, 'validation'], [404, 'not_found'], [409, 'conflict'], [409, 'concurrency.conflict'], [403, 'forbidden'],
      [422, 'business_rule'], [401, 'unauthorized'], [409, 'decision_required'], [404, 'operation_not_found'],
    ] as const) {
      expect(isRetryable(new RpcError(status, 'final', {code}))).toBe(false)
    }
    expect(isRetryable(new RpcTransportError(404, 'Not Found', ''))).toBe(false)
    expect(isRetryable(new RpcProtocolError('not JSON'))).toBe(false)
    expect(isRetryable(new TypeError('x is not a function'))).toBe(false)
    expect(isRetryable(undefined)).toBe(false)
  })

  it('type-checks the timeout and error-mapping options under NodeNext', () => {
    const generated = generateRpcClientFiles(rpcClientTestSchema())
    const usage = [
      "import { createRpcClient, isRetryable, RpcTimeoutError } from './rpc-client.js'",
      '',
      'export const client = createRpcClient({',
      "  url: 'https://example.test/rpc',",
      '  timeoutMs: 30_000,',
      "  timeoutFor: (method) => method === 'user.get' ? 180_000 : undefined,",
      "  mapError: (error, context) => new Error(context.methods.join(','), { cause: error }),",
      '})',
      "export const once = client.call('math.add', { left: 1, right: 2 }, { timeoutMs: false })",
      'export const retry = (count: number, error: unknown): boolean =>',
      '  count < 3 && (isRetryable(error) || error instanceof RpcTimeoutError)',
      '',
    ].join('\n')
    const schemasStub = [
      'export const rpcParamsSchemas: Record<string, any> = {}',
      'export const rpcResultSchemas: Record<string, any> = {}',
      'export const rpcErrorDataSchemas: Record<string, Record<string, any>> = {}',
      '',
    ].join('\n')

    expect(typeCheck({
      'rpc-types.ts': generated.typesSource,
      'rpc-client.ts': generated.clientSource,
      'rpc-schemas.ts': schemasStub,
      'usage.ts': usage,
    })).toEqual([])
  })

  it('marks an error the called method declares, and gives a call error as an open union (ADR-0170)', async () => {
    const schema = rpcClientTestSchema()
    schema.methods['math.add'].errors = {
      'math.overflow': {kind: 'business_rule', data: {type: 'object', properties: {limit: {type: 'integer'}}, required: ['limit']}},
    }
    schema.methods['user.get'].errors = {'math.other': {kind: 'conflict'}}
    const generated = generateRpcClientFiles(schema)
    const clientModule = await loadGeneratedClient(generated.clientSource) as GeneratedClientModule & {
      rpcCallError(method: string, error: unknown): (RpcErrorForTests & {declared: boolean}) | undefined
    }
    const respond = (problem: Record<string, unknown>) => clientModule.createRpcClient({
      url: 'https://example.test/rpc',
      fetch: async () => problemResponse(422, problem),
    }).call('math.add', {left: 1, right: 2}).catch((error: unknown) => error as RpcErrorForTests & {declared: boolean})

    const overflow = await respond({code: 'math.overflow', data: {limit: 5}})
    expect(overflow.declared).toBe(true)
    expect(clientModule.rpcCallError('math.add', overflow)).toBe(overflow)

    // A code a newer server added is the undeclared case, never one of the declared errors.
    const newer = await respond({code: 'math.newer'})
    expect(newer).toMatchObject({code: 'math.newer', declared: false})
    expect(clientModule.rpcCallError('math.add', newer)).toBe(newer)

    // Read for another method, the flag says what that method declares; the error itself keeps its own.
    const other = await respond({code: 'math.other'})
    const asUserGet = clientModule.rpcCallError('user.get', other)!
    expect(asUserGet).toMatchObject({code: 'math.other', declared: true, message: other.message, status: 422})
    expect(asUserGet).toBeInstanceOf(clientModule.RpcError)
    expect(other.declared).toBe(false)
    expect(clientModule.rpcCallError('math.add', new Error('x'))).toBeUndefined()
  })

  it('type-checks an exhaustive switch over the declared errors of a call under NodeNext', () => {
    const schema = rpcClientTestSchema()
    schema.methods['math.add'].errors = {
      'math.overflow': {kind: 'business_rule', data: {type: 'object', properties: {limit: {type: 'integer'}}, required: ['limit']}},
      'math.stale': {kind: 'conflict'},
    }
    const generated = generateRpcClientFiles(schema)
    const usage = [
      "import { rpcCallError } from './rpc-client.js'",
      '',
      'export function describe(caught: unknown): string {',
      "  const error = rpcCallError('math.add', caught)",
      "  if (error === undefined) return 'not an RpcError'",
      '  if (!error.declared) return `undeclared ${error.code}`',
      '  switch (error.code) {',
      "    case 'math.overflow': return `over ${error.data.limit}`",
      "    case 'math.stale': return 'stale'",
      '    default: return error satisfies never',
      '  }',
      '}',
      '',
    ].join('\n')
    const schemasStub = [
      'export const rpcParamsSchemas: Record<string, any> = {}',
      'export const rpcResultSchemas: Record<string, any> = {}',
      'export const rpcErrorDataSchemas: Record<string, Record<string, any>> = {}',
      '',
    ].join('\n')

    expect(typeCheck({
      'rpc-types.ts': generated.typesSource,
      'rpc-client.ts': generated.clientSource,
      'rpc-schemas.ts': schemasStub,
      'usage.ts': usage,
    })).toEqual([])
  })

  it('names the .ts files in its imports with importExtension ts, so plain Node loads the client', async () => {
    const generated = generateRpcClientFiles(decisionTestSchema(), {importExtension: 'ts'})

    expect(generated.clientSource).toContain("from './rpc-types.ts'")
    expect(generated.clientSource).toContain("from './rpc-schemas.ts'")
    expect(generated.clientSource).not.toContain("'./rpc-schemas.js'")
    expect(generateRpcClientFiles(decisionTestSchema()).clientSource).toContain("from './rpc-schemas.js'")

    // Node with type stripping (unflagged since Node 23.6) imports the generated .ts files themselves.
    if (!(process.features as { typescript?: unknown }).typescript) return
    const dir = mkdtempSync(join(tmpdir(), 'elarion-rpc-node-'))
    writeFileSync(join(dir, 'package.json'), JSON.stringify({type: 'module'}), 'utf-8')
    writeFileSync(join(dir, 'rpc-types.ts'), generated.typesSource, 'utf-8')
    writeFileSync(join(dir, 'rpc-client.ts'), generated.clientSource, 'utf-8')
    writeFileSync(join(dir, 'rpc-schemas.ts'), [
      'export const rpcParamsSchemas: Record<string, any> = {}',
      'export const rpcResultSchemas: Record<string, any> = {}',
      'export const rpcErrorDataSchemas: Record<string, Record<string, any>> = {}',
      '',
    ].join('\n'), 'utf-8')
    writeFileSync(join(dir, 'check.ts'), [
      "import { decisionQuestion, RpcError } from './rpc-client.ts'",
      "const error = new RpcError(409, 'Big sum', { code: 'math.big_sum', data: { limit: 10 }, kind: 'decision_required' })",
      "console.log(decisionQuestion('math.add', error)?.code)",
      '',
    ].join('\n'), 'utf-8')
    const {spawnSync} = await import('node:child_process')
    const run = spawnSync(process.execPath, [join(dir, 'check.ts')], {encoding: 'utf-8'})
    expect(run.stderr).not.toContain('Error')
    expect(run.stdout.trim()).toBe('math.big_sum')
  })

  it('propagates a transform result of null instead of falling back to the raw value', async () => {
    const generated = generateRpcClientFiles(rpcClientTestSchema())
    const clientModule = await loadGeneratedClient(generated.clientSource)

    const client = clientModule.createRpcClient({
      url: 'https://example.test/rpc',
      fetch: async () => jsonResponse(3),
      validateResults: false,
      transformResult: () => null,
    })

    await expect(client.call('math.add', {left: 1, right: 2})).resolves.toBeNull()
  })

  it('drives the instrumentation hook for each call, injecting headers and recording outcome', async () => {
    const generated = generateRpcClientFiles(rpcClientTestSchema())
    const clientModule = await loadGeneratedClient(generated.clientSource)

    const events: string[] = []
    const seenContexts: Array<{ methods: readonly string[] }> = []
    let seenTraceparent: string | null = null

    const instrumentation: TestInstrumentation = {
      startSpan(context) {
        seenContexts.push(context)
        events.push('start')
        return {
          headers: {traceparent: '00-trace-span-01'},
          setError() {
            events.push('error')
          },
          end() {
            events.push('end')
          },
        }
      },
    }

    const okClient = clientModule.createRpcClient({
      url: 'https://example.test/rpc',
      fetch: async (_input, init) => {
        seenTraceparent = new Headers(init?.headers).get('traceparent')
        return jsonResponse(3)
      },
      instrumentation,
    })

    await expect(okClient.call('math.add', {left: 1, right: 2})).resolves.toBe(3)
    expect(seenTraceparent).toBe('00-trace-span-01')
    expect(seenContexts).toEqual([{methods: ['math.add']}])
    expect(events).toEqual(['start', 'end'])

    events.length = 0
    const errorClient = clientModule.createRpcClient({
      url: 'https://example.test/rpc',
      fetch: async () => problemResponse(400, {title: 'Invalid params', code: 'validation'}),
      instrumentation,
    })

    await expect(errorClient.call('math.add', {left: 1, right: 2}))
      .rejects.toMatchObject({name: 'RpcError', status: 400, isValidation: true})
    expect(events).toEqual(['start', 'error', 'end'])
  })

  it('generates a self-contained session client + OpenFeature provider when the schema exposes elarion.session', async () => {
    const generated = generateRpcClientFiles(sessionSchema(), {
      generatedBy: 'test-generator',
      sourceLabel: 'session.json',
    })

    expect(generated.sessionClientFileName).toBe('session-client.ts')
    expect(generated.sessionClientSource).toBeDefined()
    const source = generated.sessionClientSource as string
    expect(source).toContain('export function createElarionOpenFeatureProvider')
    expect(source).toContain('export class SessionCapabilities')
    expect(source).toContain('export const Keys')
    // The session client is self-contained — it must not import the RPC types or the OpenFeature SDK.
    expect(source).not.toContain('import ')

    const sessionModule = await loadGeneratedSessionClient(source)
    const snapshot = {
      user: {id: 'u-1', isAuthenticated: true, roles: ['admin'], permissions: ['billing.write']},
      modules: {Billing: true, Experiments: false},
      flags: {'new-checkout': true},
      variants: {ForecastAlgorithm: 'neural'},
    }

    const provider = sessionModule.createElarionOpenFeatureProvider(snapshot)
    expect(provider.runsOn).toBe('client')
    expect(provider.resolveBooleanEvaluation('module.Billing', false).value).toBe(true)
    expect(provider.resolveBooleanEvaluation('module.Experiments', true).value).toBe(false)
    expect(provider.resolveBooleanEvaluation('permission.billing.write', false).value).toBe(true)
    expect(provider.resolveBooleanEvaluation('permission.billing.read', false).value).toBe(false)
    expect(provider.resolveBooleanEvaluation('role.admin', false).value).toBe(true)
    expect(provider.resolveBooleanEvaluation('new-checkout', false).value).toBe(true)
    expect(provider.resolveBooleanEvaluation('unknown-flag', false)).toMatchObject({value: false, reason: 'DEFAULT'})
    expect(provider.resolveStringEvaluation('ForecastAlgorithm', 'control')).toMatchObject({
      value: 'neural',
      variant: 'neural'
    })
    expect(provider.resolveStringEvaluation('missing', 'control')).toMatchObject({value: 'control', reason: 'DEFAULT'})

    const caps = sessionModule.createSessionCapabilities(snapshot)
    expect(caps.isModuleEnabled('Billing')).toBe(true)
    expect(caps.hasPermission('billing.write')).toBe(true)
    expect(caps.getVariant('ForecastAlgorithm')).toBe('neural')
    expect(sessionModule.Keys.module('Billing')).toBe('module.Billing')
  })

  it('reads application-contributed snapshot sections, and stays undefined when absent', async () => {
    const generated = generateRpcClientFiles(sessionSchema(), {
      generatedBy: 'test-generator',
      sourceLabel: 'session.json',
    })
    const source = generated.sessionClientSource as string
    expect(source).toContain('getSection<K extends keyof ClientSnapshotSections>(name: K): ClientSnapshotSections[K] | undefined')
    expect(source).not.toContain('import ')

    const sessionModule = await loadGeneratedSessionClient(source)
    const base = {
      user: {id: 'u-1', isAuthenticated: true, roles: [], permissions: []},
      modules: {},
      flags: {},
      variants: {},
    }

    const withSections = sessionModule.createSessionCapabilities({
      ...base,
      sections: {tenant: {name: 'Acme', theme: 'dark'}},
    })
    expect(withSections.getSection<{name: string; theme: string}>('tenant')).toEqual({
      name: 'Acme',
      theme: 'dark',
    })
    // A section the backend did not contribute reads as undefined, not as an error.
    expect(withSections.getSection('missing')).toBeUndefined()

    // A host with no contributors omits `sections` entirely — every read is undefined.
    expect(sessionModule.createSessionCapabilities(base).getSection('tenant')).toBeUndefined()
  })

  // Spec 0119: a section's type and name come from the schema.
  it('spec 0119, sections: types getSection by the sections of the schema, and takes no other name or type', () => {
    const schema = sessionSchema()
    schema.capabilities = {
      sections: {
        proxyIdentity: {
          type: 'object',
          properties: {email: {type: ['string', 'null']}, isDevelopmentIdentity: {type: 'boolean'}},
          required: ['isDevelopmentIdentity'],
        },
        tenant: {type: 'object', properties: {name: {type: 'string'}}, required: ['name']},
      },
    }
    schema.methods['elarion.session'].result = {
      type: 'object',
      properties: {sections: {type: ['object', 'null'], additionalProperties: true}},
    }
    const generated = generateRpcClientFiles(schema)
    const usage = (lines: string[]) => typeCheck({
      'rpc-types.ts': generated.typesSource,
      'session-client.ts': generated.sessionClientSource as string,
      'usage.ts': [
        "import { createSessionCapabilitiesStore, type ClientSnapshot, type SessionCapabilities } from './session-client.js'",
        "import type { RpcMethods } from './rpc-types.js'",
        'declare const capabilities: SessionCapabilities',
        ...lines,
        '',
      ].join('\n'),
    })

    expect(usage([
      "export const email: string | null | undefined = capabilities.getSection('proxyIdentity')?.email",
      "export const name: string | undefined = capabilities.getSection('tenant')?.name",
      "declare function fetchSession(): Promise<RpcMethods['elarion.session']['result']>",
      'export const store = createSessionCapabilitiesStore(async () => (await fetchSession()) as unknown as ClientSnapshot)',
      "export const live: boolean | undefined = store.getSection('proxyIdentity')?.isDevelopmentIdentity",
      '// @ts-expect-error -- no contributor declares it',
      "capabilities.getSection('tenent')",
      '// @ts-expect-error -- the type comes from the schema',
      "capabilities.getSection<{ slug: string }>('tenant')",
    ])).toEqual([])
  })

  it('spec 0119, sections: a schema without sections has no name to read', () => {
    const generated = generateRpcClientFiles(sessionSchema())
    expect(generated.sessionClientSource).toContain('export type ClientSnapshotSections = Record<never, never>')
    expect(typeCheck({
      'session-client.ts': generated.sessionClientSource as string,
      'usage.ts': [
        "import type { SessionCapabilities } from './session-client.js'",
        'declare const capabilities: SessionCapabilities',
        '// @ts-expect-error -- the host registers no contributor',
        "capabilities.getSection('tenant')",
        '',
      ].join('\n'),
    })).toEqual([])
  })

  it('emits a refreshable session capabilities store that fails closed before the first refresh', async () => {
    const generated = generateRpcClientFiles(sessionSchema(), {
      generatedBy: 'test-generator',
      sourceLabel: 'session.json',
    })
    const source = generated.sessionClientSource as string
    expect(source).toContain('export function createSessionCapabilitiesStore')
    // The store must stay structurally compatible with the contributions package's CapabilitySource — the
    // four reader methods plus subscribe — without either package importing the other.
    expect(source).toContain('subscribe(listener: () => void): () => void')
    expect(source).not.toContain('import ')

    const sessionModule = await loadGeneratedSessionClient(source)
    const snapshots = [
      {
        user: {id: 'u-1', isAuthenticated: true, roles: [], permissions: []},
        modules: {Billing: false},
        flags: {},
        variants: {},
      },
      {
        user: {id: 'u-1', isAuthenticated: true, roles: ['admin'], permissions: ['billing.write']},
        modules: {Billing: true},
        flags: {'new-checkout': true},
        variants: {ForecastAlgorithm: 'neural'},
        sections: {tenant: {name: 'Acme'}},
      },
    ]
    let fetches = 0
    const store = sessionModule.createSessionCapabilitiesStore(async () => snapshots[fetches++]!)

    // Before the first refresh every read denies — UI gated on a capability stays hidden while the
    // snapshot is in flight instead of flashing and retracting.
    expect(store.current).toBeUndefined()
    expect(store.isModuleEnabled('Billing')).toBe(false)
    expect(store.hasPermission('billing.write')).toBe(false)
    expect(store.hasRole('admin')).toBe(false)
    expect(store.isFlagEnabled('new-checkout')).toBe(false)
    expect(store.getVariant('ForecastAlgorithm')).toBeUndefined()
    expect(store.getSection('tenant')).toBeUndefined()

    let notifications = 0
    const unsubscribe = store.subscribe(() => {
      notifications++
    })

    await store.refresh()
    expect(notifications).toBe(1)
    expect(store.isModuleEnabled('Billing')).toBe(false)

    await store.refresh()
    expect(notifications).toBe(2)
    expect(store.current).toBeDefined()
    expect(store.isModuleEnabled('Billing')).toBe(true)
    expect(store.hasPermission('billing.write')).toBe(true)
    expect(store.hasRole('admin')).toBe(true)
    expect(store.isFlagEnabled('new-checkout')).toBe(true)
    expect(store.getVariant('ForecastAlgorithm')).toBe('neural')
    expect(store.getSection<{name: string}>('tenant')).toEqual({name: 'Acme'})

    // Unsubscribing stops notifications; the store keeps answering.
    unsubscribe()
    snapshots.push(snapshots[1]!)
    await store.refresh()
    expect(notifications).toBe(2)
    expect(store.isModuleEnabled('Billing')).toBe(true)
  })

  it('applies overlapping refreshes in call order, so a slow earlier fetch cannot win', async () => {
    const generated = generateRpcClientFiles(sessionSchema(), {
      generatedBy: 'test-generator',
      sourceLabel: 'session.json',
    })
    const sessionModule = await loadGeneratedSessionClient(generated.sessionClientSource as string)

    const base = {user: {id: 'u-1', isAuthenticated: true, roles: [], permissions: []}, flags: {}, variants: {}}
    const gates: Array<(snapshot: unknown) => void> = []
    const store = sessionModule.createSessionCapabilitiesStore(
      () => new Promise((resolve) => gates.push(resolve))
    )

    // Two refreshes in flight; the first (stale) one settles last.
    const first = store.refresh()
    const second = store.refresh()
    gates[1]!({...base, modules: {Billing: true}})
    await second
    expect(store.isModuleEnabled('Billing')).toBe(true)

    gates[0]!({...base, modules: {Billing: false}})
    const firstCapabilities = await first
    // The superseded fetch neither replaced `current` nor notified...
    expect(store.isModuleEnabled('Billing')).toBe(true)
    // ...but its own caller still receives its own snapshot's capabilities.
    expect(firstCapabilities.isModuleEnabled('Billing')).toBe(false)
  })

  it('omits the session client when the schema does not expose elarion.session', () => {
    const generated = generateRpcClientFiles(rpcClientTestSchema())
    expect(generated.sessionClientSource).toBeUndefined()
    expect(generated.sessionClientFileName).toBeUndefined()
  })

  it('emits an opt-in TanStack Start adapter, keeping the core client framework-neutral', () => {
    const generated = generateRpcClientFiles(rpcClientTestSchema(), {
      generatedBy: 'test-generator',
      sourceLabel: 'rpc.json',
      framework: 'tanstack-start',
    })

    expect(generated.frameworkAdapterFileName).toBe('start-adapter.ts')
    expect(generated.frameworkAdapterSource).toBeDefined()
    const source = generated.frameworkAdapterSource as string

    // Framework-specific imports live in the adapter, never in the core client.
    expect(source).toContain("import { createIsomorphicFn } from '@tanstack/react-start'")
    expect(source).toContain("import { getRequestHeader } from '@tanstack/react-start/server'")
    expect(source).toContain("from './rpc-client.js'")
    expect(source).toContain('export const forwardRequestCookie')
    expect(source).toContain('export const forwardRequestHeaders = createIsomorphicFn()')
    expect(source).toContain('export function createStartRpcApi')
    expect(source).toContain('readonly forwardHeaders?: readonly string[]')
    expect(generated.clientSource).not.toContain('@tanstack')

    // The emitted adapter is syntactically valid TypeScript (it strips to runnable JS). It can't be
    // runtime-loaded here because @tanstack/react-start is a consumer-side peer dependency.
    const transpiled = ts.transpileModule(source, {
      reportDiagnostics: true,
      compilerOptions: {module: ts.ModuleKind.ES2022, target: ts.ScriptTarget.ES2022},
    })
    expect(transpiled.diagnostics ?? []).toHaveLength(0)
    expect(transpiled.outputText).toContain('forwardRequestCookie')
  })

  it('points the adapter at a renamed client file and honors a custom adapter filename', () => {
    const generated = generateRpcClientFiles(rpcClientTestSchema(), {
      framework: 'tanstack-start',
      clientFileName: 'client/rpc.ts',
      frameworkAdapterFileName: 'client/start.ts',
    })

    expect(generated.frameworkAdapterFileName).toBe('client/start.ts')
    expect(generated.frameworkAdapterSource).toContain("from './client/rpc.js'")
  })

  it('forwards only the request cookie during SSR by default', async () => {
    const adapter = await loadGeneratedStartAdapter({
      cookie: 'session=abc',
      authorization: 'Bearer incoming',
    })

    const headers = await adapter.module.createStartRpcApi({url: '/rpc'}).headersFor()

    expect(headers).toEqual({cookie: 'session=abc'})
    expect(adapter.module.forwardRequestCookie()).toEqual({cookie: 'session=abc'})
  })

  it('forwards the configured request headers during SSR, skipping absent ones', async () => {
    const adapter = await loadGeneratedStartAdapter({
      cookie: 'session=abc',
      'x-forwarded-identity': 'token-1',
    })

    const headers = await adapter.module.createStartRpcApi({
      url: '/rpc',
      forwardHeaders: ['X-Forwarded-Identity', 'cookie', 'x-correlation-id'],
    }).headersFor()

    expect(headers).toEqual({'x-forwarded-identity': 'token-1', cookie: 'session=abc'})
    expect(adapter.receivedOptions().forwardHeaders).toBeUndefined()
  })

  it('forwards nothing for an empty forwardHeaders list and lets explicit headers win', async () => {
    const adapter = await loadGeneratedStartAdapter({cookie: 'session=abc', 'x-tenant': 'from-request'})

    expect(await adapter.module.createStartRpcApi({url: '/rpc', forwardHeaders: []}).headersFor()).toEqual({})

    const headers = await adapter.module.createStartRpcApi({
      url: '/rpc',
      forwardHeaders: ['x-tenant'],
      headers: () => ({'x-tenant': 'explicit'}),
    }).headersFor()
    expect(headers).toEqual({'x-tenant': 'explicit'})
  })

  it('forwards no request headers in the browser', async () => {
    const adapter = await loadGeneratedStartAdapter({cookie: 'session=abc', 'x-tenant': 't1'}, 'client')

    expect(await adapter.module.createStartRpcApi({url: '/rpc', forwardHeaders: ['x-tenant']}).headersFor())
      .toEqual({})
    expect(adapter.module.forwardRequestHeaders(['cookie'])).toEqual({})
  })

  it('maps an SSR failure to its response status and rewrites the rendered response', async () => {
    const adapter = await loadGeneratedStartAdapter({})
    // The errors come from the core client instance the adapter imported (the test runner may load a module twice).
    const {RpcError, RpcTransportError} = (globalThis as unknown as Record<string, {
      RpcError: new (status: number, message: string, details?: unknown) => Error
      RpcTransportError: new (status: number, statusText: string, body: string) => Error
    }>)[`${adapter.dir}:core`]
    const {ssrStatusFor, withResponseStatus} = adapter.module

    expect(ssrStatusFor(new RpcError(403, 'No.', {code: 'forbidden'}))).toBe(403)
    expect(ssrStatusFor(new RpcError(401, 'Sign in.', {code: 'unauthorized'}))).toBe(401)
    expect(ssrStatusFor(new RpcError(404, 'Gone.', {code: 'not_found'}))).toBe(404)
    const maintenance = new RpcTransportError(503, 'Service Unavailable', '{"code":"unavailable"}')
    expect(ssrStatusFor(maintenance)).toBe(503)
    expect(ssrStatusFor(new Error('Wartung.', {cause: maintenance}))).toBe(503)
    // A 503 that came with a problem details body is unavailable too.
    expect(ssrStatusFor(new RpcError(503, 'Maintenance.'))).toBe(503)
    expect(ssrStatusFor(new RpcError(400, 'Bad.', {code: 'validation'}))).toBeUndefined()
    expect(ssrStatusFor(new TypeError('boom'))).toBeUndefined()

    const rendered = new Response('<html>maintenance</html>', {status: 200, headers: {'content-type': 'text/html'}})
    const rewritten = withResponseStatus(rendered, 503)
    expect(rewritten.status).toBe(503)
    expect(rewritten.headers.get('content-type')).toBe('text/html')
    expect(rewritten.headers.get('cache-control')).toBe('no-store')
    expect(await rewritten.text()).toBe('<html>maintenance</html>')
  })

  it("consults the application's classify first, for the error and each cause", async () => {
    const adapter = await loadGeneratedStartAdapter({})
    const {RpcError, RpcTransportError} = (globalThis as unknown as Record<string, {
      RpcError: new (status: number, message: string, details?: unknown) => Error
      RpcTransportError: new (status: number, statusText: string, body: string) => Error
    }>)[`${adapter.dir}:core`]
    const {ssrStatusFor} = adapter.module
    class AppForbiddenError extends Error {}
    class AppUnavailableError extends Error {}
    const seen: unknown[] = []
    const classify = (error: unknown): number | undefined => {
      seen.push(error)
      if (error instanceof AppUnavailableError) return 503
      if (error instanceof AppForbiddenError) return 403
      return undefined
    }

    expect(ssrStatusFor(new AppForbiddenError('No.'), {classify})).toBe(403)
    const wrapped = new Error('Render failed.', {cause: new AppUnavailableError('Later.')})
    expect(ssrStatusFor(wrapped, {classify})).toBe(503)
    // An application type it does not know falls through to the built-in mapping.
    seen.length = 0
    const notFound = new RpcError(404, 'Gone.', {code: 'not_found'})
    expect(ssrStatusFor(new Error('Mapped.', {cause: notFound}), {classify})).toBe(404)
    expect(seen).toHaveLength(2)
    expect(ssrStatusFor(new TypeError('boom'), {classify})).toBeUndefined()
    // classify wins over the built-in mapping.
    const unavailable = new RpcTransportError(503, 'Service Unavailable', '')
    expect(ssrStatusFor(unavailable, {classify: () => 502})).toBe(502)
    expect(ssrStatusFor(unavailable, {})).toBe(503)
    // A cyclic cause chain ends.
    const cyclic = new Error('a') as Error & { cause?: unknown }
    cyclic.cause = cyclic
    expect(ssrStatusFor(cyclic, {classify: () => undefined})).toBeUndefined()
  })

  it("rewrites TanStack Start's stream result, keeping its cleanup attached, and sets extra headers", async () => {
    const adapter = await loadGeneratedStartAdapter({})
    const {withResponseStatus} = adapter.module
    let cancelled: unknown = 'not cancelled'
    const body = new ReadableStream<Uint8Array>({
      start(controller) {
        controller.enqueue(new TextEncoder().encode('<html>forbidden</html>'))
      },
      cancel(reason) {
        cancelled = reason
      },
    })
    // The stream result TanStack Start's handler callback returns (router-core's SsrResponse).
    let disposed = false
    const streamResult = {
      response: new Response(body, {status: 500, headers: {'content-type': 'text/html'}}),
      serverSsrCleanup: 'stream' as const,
      dispose(reason?: unknown): undefined {
        disposed = true
        void body.cancel(reason).catch(() => {})
        return undefined
      },
    }

    const rewritten = withResponseStatus(streamResult, 403, {'x-reason': 'forbidden'})

    expect(rewritten).not.toBe(streamResult)
    expect(rewritten.serverSsrCleanup).toBe('stream')
    expect(rewritten.dispose).toBe(streamResult.dispose)
    expect(rewritten.response.status).toBe(403)
    expect(rewritten.response.headers.get('content-type')).toBe('text/html')
    expect(rewritten.response.headers.get('x-reason')).toBe('forbidden')
    expect(rewritten.response.headers.get('cache-control')).toBeNull()
    // The body is handed over, not copied: disposing the result cancels the stream the rewritten response carries.
    rewritten.dispose('aborted')
    expect(disposed).toBe(true)
    expect(cancelled).toBe('aborted')

    // Headers given win over the rendered ones, and a given Cache-Control replaces the 503 default.
    const maintenance = withResponseStatus(
      {response: new Response('<html>later</html>', {status: 500}), serverSsrCleanup: 'none' as const},
      503,
      new Headers({'retry-after': '30', 'cache-control': 'private, max-age=0'}),
    )
    expect(maintenance.serverSsrCleanup).toBe('none')
    expect(maintenance.response.status).toBe(503)
    expect(maintenance.response.headers.get('retry-after')).toBe('30')
    expect(maintenance.response.headers.get('cache-control')).toBe('private, max-age=0')
    expect(await maintenance.response.text()).toBe('<html>later</html>')

    // Same status and no headers: the result comes back as it was; same status with headers still sets them.
    const ok = new Response('ok', {status: 200})
    expect(withResponseStatus(ok, 200)).toBe(ok)
    const tagged = withResponseStatus(new Response('ok', {status: 200}), 200, [['x-tag', 'a']])
    expect(tagged.status).toBe(200)
    expect(tagged.headers.get('x-tag')).toBe('a')
  })

  it("type-checks the SSR helpers against TanStack Start's handler callback result under NodeNext", () => {
    const generated = generateRpcClientFiles(rpcClientTestSchema(), {framework: 'tanstack-start'})
    const schemasStub = [
      'export const rpcParamsSchemas: Record<string, any> = {}',
      'export const rpcResultSchemas: Record<string, any> = {}',
      'export const rpcErrorDataSchemas: Record<string, Record<string, any>> = {}',
      '',
    ].join('\n')
    // The handler callback types as @tanstack/router-core 1.171 declares them (ssr/handlerCallback.d.ts), which
    // @tanstack/react-start/server re-exports as HandlerCallback.
    const usage = [
      "import { createStartRpcApi, ssrStatusFor, withResponseStatus, type SsrRenderResult } from './start-adapter.js'",
      '// The url is optional: the client defaults to the schema prefix.',
      'export const api = createStartRpcApi()',
      '',
      'type SsrResponse =',
      "  | { response: Response; serverSsrCleanup: 'none' }",
      "  | { response: Response; serverSsrCleanup: 'stream'; dispose: (reason?: unknown) => undefined }",
      'type HandlerCallbackResult = Response | SsrResponse',
      'type HandlerCallback = (ctx: { request: Request; router: unknown; responseHeaders: Headers }) =>',
      '  HandlerCallbackResult | Promise<HandlerCallbackResult>',
      '',
      'class AppForbiddenError extends Error {}',
      'declare const render: HandlerCallback',
      'declare const failure: () => unknown',
      '',
      'export const handler: HandlerCallback = async (ctx) => {',
      '  const result = await render(ctx)',
      '  const status = ssrStatusFor(failure(), {',
      '    classify: (error) => (error instanceof AppForbiddenError ? 403 : undefined),',
      '  })',
      "  return status === undefined ? result : withResponseStatus(result, status, { 'retry-after': '30' })",
      '}',
      'export const plain: Response = withResponseStatus(new Response(null), 503)',
      "declare const streamed: Extract<SsrResponse, { serverSsrCleanup: 'stream' }>",
      'export const keptDispose: (reason?: unknown) => undefined = withResponseStatus(streamed, 403).dispose',
      'export const accepted: SsrRenderResult = streamed',
      '',
    ].join('\n')

    expect(typeCheck({
      'rpc-types.ts': generated.typesSource,
      'rpc-client.ts': generated.clientSource,
      'rpc-schemas.ts': schemasStub,
      'start-adapter.ts': generated.frameworkAdapterSource as string,
      'usage.ts': usage,
      ...tanstackStartStub(),
    })).toEqual([])
  })

  it('recognises an unavailable service in the core client, through a mapped error', async () => {
    const generated = generateRpcClientFiles(rpcClientTestSchema())
    const clientModule = await loadGeneratedClient(generated.clientSource) as unknown as {
      isServiceUnavailable(error: unknown): boolean
      RpcTransportError: new (status: number, statusText: string, body: string) => Error
    }
    const unavailable = new clientModule.RpcTransportError(503, 'Service Unavailable', '')

    expect(clientModule.isServiceUnavailable(unavailable)).toBe(true)
    expect(clientModule.isServiceUnavailable(new Error('mapped', {cause: unavailable}))).toBe(true)
    expect(clientModule.isServiceUnavailable(new clientModule.RpcTransportError(500, 'Internal', ''))).toBe(false)
  })

  it('omits the framework adapter by default', () => {
    const generated = generateRpcClientFiles(rpcClientTestSchema())
    expect(generated.frameworkAdapterSource).toBeUndefined()
    expect(generated.frameworkAdapterFileName).toBeUndefined()
  })

  it('emits typed vocabulary constants from the schema capabilities block', async () => {
    const schema = sessionSchema()
    schema.capabilities = {
      modules: {
        Clients: {features: ['client-portal-v2', 'bulk-import']},
        Invoicing: {features: ['late-fees']},
      },
      permissions: [
        {permission: 'clients.read', resource: 'clients', verb: 'read'},
        {permission: 'clients.write', resource: 'clients', verb: 'write'},
        {permission: 'invoices.read', resource: 'invoices', verb: 'read'},
      ],
      roles: ['billing-admin'],
    }

    const generated = generateRpcClientFiles(schema, {generatedBy: 'test', sourceLabel: 'session.json'})
    const source = generated.sessionClientSource as string

    // Const objects with literal-union type aliases — a typo in a capability check is a compile error.
    expect(source).toContain('export const Modules = {')
    expect(source).toContain('"Clients": "Clients",')
    expect(source).toContain('export type ModuleName = (typeof Modules)[keyof typeof Modules]')
    expect(source).toContain('export const Flags = {')
    expect(source).toContain('"bulk-import": "bulk-import",')
    expect(source).toContain('export const Permissions = {')
    expect(source).toContain('"read": "clients.read",')
    expect(source).toContain(
      'export type PermissionName = "clients.read" | "clients.write" | "invoices.read"'
    )
    expect(source).toContain('export const Roles = {')
    // Still self-contained.
    expect(source).not.toContain('import ')

    // The vocabulary is real runtime data, usable as lookup constants.
    const sessionModule = (await loadGeneratedSessionClient(source)) as SessionClientModule & {
      Modules: Record<string, string>
      Permissions: Record<string, Record<string, string>>
    }
    expect(sessionModule.Modules.Clients).toBe('Clients')
    expect(sessionModule.Permissions.clients.write).toBe('clients.write')
    expect(sessionModule.Keys.permission(sessionModule.Permissions.clients.read)).toBe(
      'permission.clients.read'
    )
  })

  it('generates the same client whether or not the schema lists permission sets', () => {
    const schema = sessionSchema()
    schema.capabilities = {
      permissions: [{permission: 'timeTracking.book', resource: 'timeTracking', verb: 'book'}],
    }
    const without = generateRpcClientFiles(schema, {generatedBy: 'test', sourceLabel: 'session.json'})
    schema.capabilities.permissionSets = [
      {
        id: 'timeTracking:bookTime',
        module: 'TimeTracking',
        name: 'bookTime',
        label: 'Book time',
        permissions: ['timeTracking.book'],
      },
    ]

    const withSets = generateRpcClientFiles(schema, {generatedBy: 'test', sourceLabel: 'session.json'})

    // Code checks permissions, never sets: the vocabulary does not name them.
    expect(withSets).toEqual(without)
    expect(withSets.sessionClientSource).not.toContain('timeTracking:bookTime')
  })

  it('falls back to string aliases when the schema has no capabilities block', () => {
    const generated = generateRpcClientFiles(sessionSchema(), {generatedBy: 'test', sourceLabel: 'session.json'})
    const source = generated.sessionClientSource as string

    expect(source).toContain('export type ModuleName = string')
    expect(source).toContain('export type FlagName = string')
    expect(source).toContain('export type PermissionName = string')
    expect(source).toContain('export type RoleName = string')
    expect(source).not.toContain('export const Modules')
    expect(source).not.toContain('export const Permissions')
  })

  it('sends an idempotency key in the Idempotency-Key header of idempotent operations, and honors overrides', async () => {
    const schema = rpcClientTestSchema()
    schema.methods['math.add'].idempotent = true

    const generated = generateRpcClientFiles(schema)
    expect(generated.clientSource).toContain('rpcIdempotentMethods')
    expect(generated.clientSource).not.toContain('_meta')

    const clientModule = await loadGeneratedClient(generated.clientSource)
    const requests: RecordedRequest[] = []
    const fetchImpl: FetchLike = async (input, init) => {
      requests.push(recordRequest(input, init))
      return jsonResponse(input.toString().endsWith('/math.add') ? 3 : {id: 'u', name: 'n'})
    }
    const key = (index: number) => requests[index].headers.get('idempotency-key')

    const rpc = clientModule.createRpcApi({url: 'https://example.test/rpc', fetch: fetchImpl})

    await rpc.math.add({left: 1, right: 2})
    expect(key(0)).toEqual(expect.any(String))
    expect((key(0) ?? '').length).toBeGreaterThan(0)
    // The key travels in the header only: the body is the params as given.
    expect(requests[0].body).toEqual({left: 1, right: 2})

    // A non-idempotent operation never gets a key.
    await rpc.user.get({id: 'x'})
    expect(key(1)).toBeNull()

    // A caller-supplied key (stable across a retry layer's retries) is used verbatim.
    await rpc.math.add({left: 1, right: 2}, {idempotencyKey: 'fixed-key'})
    expect(key(2)).toBe('fixed-key')

    // `false` disables the key for a single call.
    await rpc.math.add({left: 1, right: 2}, {idempotencyKey: false})
    expect(key(3)).toBeNull()

    // Each call gets its own key.
    await rpc.math.add({left: 1, right: 2})
    expect(key(4)).toEqual(expect.any(String))
    expect(key(4)).not.toBe(key(0))

    // Globally disabling opts every operation out; a generator replaces the default keys.
    const off = clientModule.createRpcApi({url: 'https://example.test/rpc', fetch: fetchImpl, idempotency: {enabled: false}})
    await off.math.add({left: 1, right: 2})
    expect(key(5)).toBeNull()
    const custom = clientModule.createRpcApi({fetch: fetchImpl, idempotency: {generateKey: () => 'generated'}})
    await custom.math.add({left: 1, right: 2})
    expect(key(6)).toBe('generated')
  })

  it('pre-validates request params against the generated params schemas', async () => {
    const generated = generateRpcClientFiles(rpcClientTestSchema())
    const clientModule = await loadGeneratedClient(generated.clientSource)
    let fetchCalls = 0

    const fetchImpl: FetchLike = async () => {
      fetchCalls += 1
      return jsonResponse(3)
    }

    const rpc = clientModule.createRpcApi({url: 'https://example.test/rpc', fetch: fetchImpl})

    await expect(rpc.math.add({left: 1, right: 2})).resolves.toBe(3)
    expect(fetchCalls).toBe(1)

    // Invalid params fail locally with a descriptive error and never reach the wire.
    await expect(rpc.math.add({left: 'one', right: 2})).rejects.toMatchObject({
      name: 'RpcParamsValidationError',
      method: 'math.add',
      message: expect.stringContaining('math.add'),
    })
    expect(fetchCalls).toBe(1)

    // validateParams: false opts out of pre-flight validation entirely.
    const unchecked = clientModule.createRpcApi({
      url: 'https://example.test/rpc',
      fetch: fetchImpl,
      validateParams: false,
    })
    await expect(unchecked.math.add({left: 'one', right: 2})).resolves.toBe(3)
    expect(fetchCalls).toBe(2)
  })

  it('generates the client of one module from a module schema, naming the module', async () => {
    const schema: RpcSchema = {
      prefix: '/api',
      module: 'Invoicing',
      methods: {
        'invoices.create': {
          module: 'Invoicing',
          params: {type: 'object', properties: {number: {type: 'string'}}, required: ['number']},
          result: {type: 'object', properties: {id: {type: 'string'}}, required: ['id']},
        },
        'invoices.list': {
          module: 'Invoicing',
          readOnly: true,
          params: {type: 'object'},
          result: {type: 'array', items: {type: 'string'}},
        },
      },
    }
    const generated = generateRpcClientFiles(schema)

    expect(generated.methodCount).toBe(2)
    expect(generated.clientSource).toContain('// Module: Invoicing')
    expect(generated.clientSource).toContain('export const rpcModule = "Invoicing" as const')
    expect(generated.clientSource).toContain('const rpcMethodNames = [\n  "invoices.create",\n  "invoices.list",\n]')
    expect(generated.typesSource).toContain('"invoices.create": {')
    expect(generated.typesSource).not.toContain('math.add')
    // A host schema names no module.
    expect(generateRpcClientFiles(rpcClientTestSchema()).clientSource).not.toContain('rpcModule')

    const clientModule = await loadGeneratedClient(generated.clientSource) as unknown as {
      rpcModule: string
      createRpcApi(options: ClientOptionsForTests): { invoices: { list(params: unknown): Promise<unknown> } }
    }
    expect(clientModule.rpcModule).toBe('Invoicing')
    const requests: RecordedRequest[] = []
    const rpc = clientModule.createRpcApi({
      fetch: async (input, init) => {
        requests.push(recordRequest(input, init))
        return jsonResponse(['a'])
      },
      validateParams: false,
      validateResults: false,
    })
    await expect(rpc.invoices.list({})).resolves.toEqual(['a'])
    expect(requests.map((request) => [request.method, request.url])).toEqual([['QUERY', '/api/invoices.list']])

    expect(typeCheck({
      'rpc-types.ts': generated.typesSource,
      'rpc-client.ts': generated.clientSource,
      'rpc-schemas.ts': [
        'export const rpcParamsSchemas: Record<string, any> = {}',
        'export const rpcResultSchemas: Record<string, any> = {}',
        'export const rpcErrorDataSchemas: Record<string, Record<string, any>> = {}',
        '',
      ].join('\n'),
      'usage.ts': [
        "import { createRpcApi, rpcModule } from './rpc-client.js'",
        "const name: 'Invoicing' = rpcModule",
        'export const rpc = createRpcApi()',
        "export const created = rpc.invoices.create({ number: '7' })",
        'export { name }',
        '',
      ].join('\n'),
    })).toEqual([])
  })

  // Spec 0049: a module's client carries its capability vocabulary (ADR-0200). Each test is named after the spec's story
  // and the number of its acceptance scenario.
  it('spec 0049, bind the kit 1: writes vocabulary.ts for a module schema: its module, its permissions by resource and verb, and their union', async () => {
    const generated = generateRpcClientFiles(timeTrackingModuleSchema(), {generatedBy: 'test', sourceLabel: 'module.json'})

    expect(generated.vocabularyFileName).toBe('vocabulary.ts')
    const source = generated.vocabularySource as string
    expect(source).toContain('// Source: module.json\n// Module: TimeTracking\n')
    expect(source).toContain('export const Modules = {\n  "TimeTracking": "TimeTracking",\n} as const')
    expect(source).toContain('export type ModuleName = (typeof Modules)[keyof typeof Modules]')
    expect(source).toContain(
      'export const Permissions = {\n  "timeTracking": {\n    "book": "timeTracking.book",\n'
      + '    "listEntries": "timeTracking.listEntries",\n  },\n} as const'
    )
    expect(source).toContain('export type PermissionName = "timeTracking.book" | "timeTracking.listEntries"')
    expect(source).toContain('export interface ModuleVocabulary {')
    // FR-007: self-contained.
    expect(source).not.toContain('import ')

    const vocabulary = await importGeneratedSource<{
      Modules: Record<string, string>
      Permissions: Record<string, Record<string, string>>
    }>(source, 'vocabulary.mjs')
    expect(vocabulary.Modules).toEqual({TimeTracking: 'TimeTracking'})
    expect(vocabulary.Permissions.timeTracking.listEntries).toBe('timeTracking.listEntries')
  })

  it('spec 0049, bind the kit 2: rejects a when clause naming a permission or module outside the module vocabulary under NodeNext', () => {
    const generated = generateRpcClientFiles(timeTrackingModuleSchema())
    expect(typeCheck({
      ...contributionKitStub(),
      'vocabulary.ts': generated.vocabularySource as string,
      'manifest.ts': [
        "import { createContributionKit } from '@swimmesberger/elarion-contributions'",
        "import { Modules, Permissions, type ModuleVocabulary } from './vocabulary.js'",
        '',
        'const { defineModule } = createContributionKit<ModuleVocabulary>()',
        'export const ok = defineModule({ name: "TimeTracking", when: { module: Modules.TimeTracking, permission: Permissions.timeTracking.listEntries } })',
        "export const literal = defineModule({ name: 'TimeTracking', when: { module: 'TimeTracking', permission: 'timeTracking.book' } })",
        '// @ts-expect-error -- a misspelled permission',
        "export const typo = defineModule({ name: 'TimeTracking', when: { permission: 'timeTracking.listEntrys' } })",
        '// @ts-expect-error -- another module',
        "export const foreign = defineModule({ name: 'TimeTracking', when: { module: 'Invoicing' } })",
        '',
      ].join('\n'),
    })).toEqual([])
  })

  it('spec 0049, bind the kit 3: fails to compile a when clause whose operation was removed and the client generated again', () => {
    const schema = timeTrackingModuleSchema()
    delete schema.methods['timeTracking.listEntries']
    schema.capabilities!.permissions = schema.capabilities!.permissions!.filter((p) => p.verb !== 'listEntries')
    const generated = generateRpcClientFiles(schema)

    const diagnostics = typeCheck({
      ...contributionKitStub(),
      'vocabulary.ts': generated.vocabularySource as string,
      'manifest.ts': [
        "import { createContributionKit } from '@swimmesberger/elarion-contributions'",
        "import { Permissions, type ModuleVocabulary } from './vocabulary.js'",
        'const { defineModule } = createContributionKit<ModuleVocabulary>()',
        'export const stale = defineModule({ name: "TimeTracking", when: { permission: Permissions.timeTracking.listEntries } })',
        "export const staleLiteral = defineModule({ name: 'TimeTracking', when: { permission: 'timeTracking.listEntries' } })",
        '',
      ].join('\n'),
    })
    expect(diagnostics).toHaveLength(2)
    expect(diagnostics[0]).toMatch(/^manifest\.ts:4: Property 'listEntries' does not exist/)
    expect(diagnostics[1]).toMatch(/^manifest\.ts:5: /)
  })

  it('spec 0049, flags and roles 1: writes the flags the module exposes and the roles its operations require', () => {
    const schema = timeTrackingModuleSchema()
    schema.capabilities!.modules = {TimeTracking: {features: ['timeTracking.rounding', 'timeTracking.approval']}}
    schema.capabilities!.roles = ['approver']
    const source = generateRpcClientFiles(schema).vocabularySource as string

    expect(source).toContain(
      'export const Flags = {\n  "timeTracking.approval": "timeTracking.approval",\n'
      + '  "timeTracking.rounding": "timeTracking.rounding",\n} as const'
    )
    expect(source).toContain('export type FlagName = (typeof Flags)[keyof typeof Flags]')
    expect(source).toContain('export const Roles = {\n  "approver": "approver",\n} as const')
    expect(source).toContain('export type RoleName = (typeof Roles)[keyof typeof Roles]')
  })

  it('spec 0049, flags and roles 2: types the flag and role of a module that declares none as never, so a when clause naming one fails', () => {
    const generated = generateRpcClientFiles(timeTrackingModuleSchema())
    const source = generated.vocabularySource as string

    expect(source).toContain('export type FlagName = never')
    expect(source).toContain('export type RoleName = never')
    expect(source).not.toContain('export const Flags')
    expect(source).not.toContain('export const Roles')
    expect(typeCheck({
      ...contributionKitStub(),
      'vocabulary.ts': source,
      'manifest.ts': [
        "import { createContributionKit } from '@swimmesberger/elarion-contributions'",
        "import type { ModuleVocabulary } from './vocabulary.js'",
        'const { defineModule } = createContributionKit<ModuleVocabulary>()',
        '// @ts-expect-error -- the module exposes no flag',
        "export const flag = defineModule({ name: 'TimeTracking', when: { flag: 'timeTracking.rounding' } })",
        '// @ts-expect-error -- the module requires no role',
        "export const role = defineModule({ name: 'TimeTracking', when: { role: 'approver' } })",
        '',
      ].join('\n'),
    })).toEqual([])
  })

  it('spec 0049, FR-005: types a module schema without a permission as never and still names the module', () => {
    const schema = timeTrackingModuleSchema()
    delete schema.capabilities
    const source = generateRpcClientFiles(schema).vocabularySource as string

    expect(source).toContain('"TimeTracking": "TimeTracking",')
    expect(source).toContain('export type PermissionName = never')
    expect(source).not.toContain('export const Permissions')
  })

  it('spec 0049, unchanged 1: writes no vocabulary for a host schema, and the Billing application\'s client as committed', () => {
    for (const schema of [rpcClientTestSchema(), sessionSchema()]) {
      const generated = generateRpcClientFiles(schema)
      expect(generated.vocabularyFileName).toBeUndefined()
      expect(generated.vocabularySource).toBeUndefined()
    }

    const billing = generateFromCommittedSample('Billing.Web', 'Billing sample (rpc-schema.json)')
    expect(billing.generated.vocabularySource).toBeUndefined()
    expect(billing.generated.sessionClientSource).toBe(billing.committed('session-client.ts'))
    expect(billing.generated.typesSource).toBe(billing.committed('rpc-types.ts'))
    expect(billing.generated.schemasSource).toBe(billing.committed('rpc-schemas.ts'))
    expect(billing.generated.clientSource).toBe(billing.committed('rpc-client.ts'))
  })

  it('spec 0049, unchanged 2: leaves the core files of a module schema as they were, beside its vocabulary', async () => {
    // The module's client is generated by the build, not committed (ADR-0214); its last committed copy is the snapshot.
    const timeTracking = generateFromCommittedSample('suite/time-tracking/web', 'TimeTracking module (rpc-schema.json)', 'rpc-schema.json')
    await expect(timeTracking.generated.typesSource).toMatchFileSnapshot('__snapshots__/time-tracking/rpc-types.ts')
    await expect(timeTracking.generated.schemasSource).toMatchFileSnapshot('__snapshots__/time-tracking/rpc-schemas.ts')
    await expect(timeTracking.generated.clientSource).toMatchFileSnapshot('__snapshots__/time-tracking/rpc-client.ts')
    await expect(timeTracking.generated.vocabularySource).toMatchFileSnapshot('__snapshots__/time-tracking/vocabulary.ts')
  })

  it('spec 0049, joins the application 1: a manifest bound to ModuleVocabulary joins a registry of the default vocabulary', () => {
    const generated = generateRpcClientFiles(timeTrackingModuleSchema())
    expect(typeCheck({
      ...contributionKitStub(),
      'vocabulary.ts': generated.vocabularySource as string,
      'manifest.ts': [
        "import { createContributionKit, createRouteGuards, type ModuleManifest } from '@swimmesberger/elarion-contributions'",
        "import { Modules, Permissions, type ModuleVocabulary } from './vocabulary.js'",
        'const { defineModule } = createContributionKit<ModuleVocabulary>()',
        'export const guards = createRouteGuards<ModuleVocabulary>()',
        'const manifest = defineModule({ name: Modules.TimeTracking, when: { permission: Permissions.timeTracking.book } })',
        'export const registry: readonly ModuleManifest[] = [manifest]',
        '',
      ].join('\n'),
    })).toEqual([])
  })

  it('FR-007 type-checks every file generated from a module schema under NodeNext, with ts imports too', () => {
    const generated = generateRpcClientFiles(timeTrackingModuleSchema(), {importExtension: 'ts', vocabularyFileName: 'caps.ts'})
    expect(generated.vocabularyFileName).toBe('caps.ts')
    expect(typeCheck({
      'rpc-types.ts': generated.typesSource,
      'rpc-schemas.ts': generated.schemasSource,
      'rpc-client.ts': generated.clientSource,
      'caps.ts': generated.vocabularySource as string,
      'usage.ts': [
        "import { rpcModule } from './rpc-client.ts'",
        "import { Modules, type ModuleName } from './caps.ts'",
        'export const same: ModuleName = rpcModule',
        'export const name: typeof rpcModule = Modules.TimeTracking',
        '',
      ].join('\n'),
    }, {allowImportingTsExtensions: true})).toEqual([])
  })

  it('exposes params validation issues as field errors keyed like the server', async () => {
    const generated = generateRpcClientFiles(rpcClientTestSchema())
    const clientModule = await loadGeneratedClient(generated.clientSource)
    const rpc = clientModule.createRpcApi({url: 'https://example.test/rpc', fetch: async () => jsonResponse({})})

    // Through the call path: the stub params schema throws a Zod-shaped error (an `issues` array).
    await expect(rpc.user.get({id: 7})).rejects.toMatchObject({
      name: 'RpcParamsValidationError',
      fieldErrors: {id: ['Expected string id']},
    })

    // Zod issue paths become the server's ValidationErrorData.fieldErrors keys (MicrosoftRequestValidator):
    // member names joined with ".", indexes as "[i]", "" for the params object itself; messages grouped per key.
    const cause = {
      issues: [
        {path: ['code'], message: 'Code must be three capital letters.'},
        {path: ['address', 'street'], message: 'Street is too long.'},
        {path: ['deliveries', 1, 'street'], message: 'Street is too long.'},
        {path: ['matrix', 0, 2], message: 'Too small.'},
        {path: [], message: 'Expected object.'},
        {path: ['code'], message: 'Code must be at most 20 characters.'},
        {path: ['constructor'], message: 'Required.'},
      ],
    }
    const error = new clientModule.RpcParamsValidationError('user.get', cause)

    expect(error.cause).toBe(cause)
    expect(error.fieldErrors).toEqual({
      code: ['Code must be three capital letters.', 'Code must be at most 20 characters.'],
      'address.street': ['Street is too long.'],
      'deliveries[1].street': ['Street is too long.'],
      'matrix[0][2]': ['Too small.'],
      '': ['Expected object.'],
      constructor: ['Required.'],
    })
    expect(Object.hasOwn(error.fieldErrors, 'constructor')).toBe(true)

    // A cause without Zod issues still yields an (empty) field-error map.
    expect(new clientModule.RpcParamsValidationError('user.get', new Error('boom')).fieldErrors).toEqual({})
  })
})

interface SessionClientModule {
  createElarionOpenFeatureProvider(snapshot: unknown): {
    runsOn: string
    resolveBooleanEvaluation(flagKey: string, defaultValue: boolean): { value: boolean; reason: string }
    resolveStringEvaluation(flagKey: string, defaultValue: string): { value: string; variant?: string; reason: string }
  }

  createSessionCapabilities(snapshot: unknown): {
    isModuleEnabled(name: string): boolean
    hasPermission(permission: string): boolean
    hasRole(role: string): boolean
    isFlagEnabled(name: string): boolean
    getVariant(name: string): string | undefined
    getSection<T = unknown>(name: string): T | undefined
  }

  createSessionCapabilitiesStore(fetchSnapshot: () => Promise<unknown>): {
    readonly current: {isModuleEnabled(name: string): boolean} | undefined
    refresh(): Promise<{isModuleEnabled(name: string): boolean}>
    subscribe(listener: () => void): () => void
    isModuleEnabled(name: string): boolean
    hasPermission(permission: string): boolean
    hasRole(role: string): boolean
    isFlagEnabled(name: string): boolean
    getVariant(name: string): string | undefined
    getSection<T = unknown>(name: string): T | undefined
  }

  Keys: { module(name: string): string; permission(permission: string): string; role(role: string): string }
}

function sessionSchema(): RpcSchema {
  return {
    methods: {
      'elarion.session': {
        params: {type: 'object', properties: {}},
        result: {type: 'object', properties: {}},
      },
    },
  }
}

// A module schema as the export writes it for `--module TimeTracking`: two operations, each requiring its permission.
function timeTrackingModuleSchema(): RpcSchema {
  const operation = (permission: string) => ({
    module: 'TimeTracking',
    params: {type: 'object'},
    result: {type: 'object'},
    requires: {authenticated: true, permissions: [permission]},
  })
  return {
    prefix: '/rpc',
    module: 'TimeTracking',
    methods: {
      'timeTracking.listEntries': {...operation('timeTracking.listEntries'), readOnly: true},
      'timeTracking.book': operation('timeTracking.book'),
    },
    capabilities: {
      modules: {TimeTracking: {features: []}},
      permissions: [
        {permission: 'timeTracking.listEntries', resource: 'timeTracking', verb: 'listEntries'},
        {permission: 'timeTracking.book', resource: 'timeTracking', verb: 'book'},
      ],
    },
  }
}

// The vocabulary constraint and the when-clause axes of @swimmesberger/elarion-contributions, as declarations: the
// generator's tests do not depend on that package, so this stand-in repeats its types (`Vocabulary`, `Axis`,
// `WhenClause`, the manifest's `name` and `when`, `createRouteGuards`); the Billing sample's UI package checks the generated vocabulary against the real one.
function contributionKitStub(): Record<string, string> {
  return {
    'node_modules/@swimmesberger/elarion-contributions/package.json': JSON.stringify({
      name: '@swimmesberger/elarion-contributions',
      type: 'module',
      exports: {'.': {types: './index.d.ts'}},
    }),
    'node_modules/@swimmesberger/elarion-contributions/index.d.ts': [
      'export interface Vocabulary { module?: string; permission?: string; flag?: string; role?: string }',
      'type Axis<V extends Vocabulary, K extends keyof Vocabulary> = Extract<V[K], string>',
      'export interface WhenClause<V extends Vocabulary = Vocabulary> {',
      '  readonly module?: Axis<V, "module">',
      '  readonly permission?: Axis<V, "permission">',
      '  readonly flag?: Axis<V, "flag">',
      '  readonly role?: Axis<V, "role">',
      '}',
      'export interface ModuleManifest<V extends Vocabulary = Vocabulary> { readonly name: string; readonly when?: WhenClause<V> }',
      'export declare function createContributionKit<V extends Vocabulary>(): { defineModule(manifest: ModuleManifest<V>): ModuleManifest<V> }',
      'export declare function createRouteGuards<V extends Vocabulary>(): { redirectUnless(when: WhenClause<V>): void }',
      '',
    ].join('\n'),
  }
}

async function loadGeneratedSessionClient(source: string): Promise<SessionClientModule> {
  return await importGeneratedSource<SessionClientModule>(source, 'session-client.mjs')
}

// Transpiles one self-contained generated file (it imports nothing) and imports it.
async function importGeneratedSource<T>(source: string, fileName: string): Promise<T> {
  const dir = mkdtempSync(join(tmpdir(), 'elarion-generated-'))
  const jsSource = ts.transpileModule(source, {
    compilerOptions: {
      module: ts.ModuleKind.ES2022,
      target: ts.ScriptTarget.ES2022,
    },
  }).outputText

  writeFileSync(join(dir, fileName), jsSource, 'utf-8')
  return await import(pathToFileURL(join(dir, fileName)).href) as T
}

// Generates a Billing sample package's client from the schema its gen:rpc script reads (the package's parent folder's
// rpc-schema.json), with the source label it passes, beside the files committed in the package's src/generated.
function generateFromCommittedSample(packageDir: string, sourceLabel: string, schemaPath = '../rpc-schema.json') {
  const root = new URL(`../../../samples/Billing/${packageDir}/`, import.meta.url)
  const schema = JSON.parse(readFileSync(new URL(schemaPath, root), 'utf-8')) as RpcSchema
  return {
    generated: generateRpcClientFiles(schema, {sourceLabel}),
    committed: (fileName: string): string => readFileSync(new URL(`src/generated/${fileName}`, root), 'utf-8'),
  }
}

function invalidationTestSchema(): RpcSchema {
  const method = (readOnly: boolean, resources?: string[]) => ({
    params: {type: 'object'},
    result: {type: 'string'},
    ...(readOnly ? {readOnly: true} : {}),
    ...(resources ? {resources} : {}),
  })
  return {
    methods: {
      'invoices.get': method(true),
      'invoices.list': method(true),
      'invoices.rename': method(false),
      // [Writes("billing.accounts", "notifications")]: the exporter writes the resolved list, name resource included.
      'invoices.finalise': method(false, ['billing.accounts', 'invoices', 'notifications']),
      'notifications.list': method(true, ['invoices.approvals', 'notifications']),
      // [Writes(IncludeNameResource = false)] with nothing declared.
      'reports.render': method(false, []),
      'ping': method(true),
    },
  }
}

function rpcClientTestSchema(): RpcSchema {
  return {
    methods: {
      'math.add': {
        params: {
          type: 'object',
          properties: {
            left: {type: 'number'},
            right: {type: 'number'},
          },
          required: ['left', 'right'],
        },
        result: {type: 'number'},
      },
      'user.get': {
        params: {
          type: 'object',
          properties: {
            id: {type: 'string'},
          },
          required: ['id'],
        },
        result: {
          type: 'object',
          properties: {
            id: {type: 'string'},
            name: {type: 'string'},
          },
          required: ['id', 'name'],
        },
      },
    },
  }
}

function decisionTestSchema(): RpcSchema {
  const schema = rpcClientTestSchema()
  const add = schema.methods['math.add']
  return {
    ...schema,
    methods: {
      ...schema.methods,
      'math.add': {
        ...add,
        params: {
          type: 'object',
          properties: {
            left: {type: 'number'},
            right: {type: 'number'},
            // The server narrows the decisions member to the declared decisions: one answer shape per code.
            decisions: {
              type: ['array', 'null'],
              items: {
                anyOf: [
                  {
                    type: 'object',
                    properties: {
                      code: {type: 'string', enum: ['math.big_sum']},
                      option: {type: 'string', enum: ['confirm']},
                    },
                    required: ['code'],
                  },
                  {
                    type: 'object',
                    properties: {
                      code: {type: 'string', enum: ['math.per_item']},
                      item: {type: 'string'},
                      option: {type: 'string', enum: ['keep', 'drop']},
                    },
                    required: ['code', 'item', 'option'],
                  },
                ],
              },
            },
          },
          required: ['left', 'right'],
        },
        errors: {
          'math.big_sum': {
            kind: 'decision_required',
            data: {type: 'object', properties: {limit: {type: 'number'}}, required: ['limit']},
            decision: {options: ['confirm']},
          },
          'math.per_item': {kind: 'decision_required', decision: {options: ['keep', 'drop'], perItem: true}},
        },
      },
    },
  }
}

function fileClientTestSchema(): RpcSchema {
  const fileSchema = {
    type: 'object',
    'x-elarion-file': true,
    description: 'A binary file payload; data is the base64-encoded content.',
    properties: {
      contentType: {type: 'string'},
      fileName: {type: 'string'},
      data: {type: 'string', format: 'byte'},
    },
    required: ['contentType', 'data'],
  } satisfies JsonSchema

  return {
    methods: {
      'files.roundTrip': {
        params: {
          type: 'object',
          properties: {
            container: {type: 'string'},
            required: fileSchema,
            file: fileSchema,
            attachments: {type: 'array', items: fileSchema},
          },
          required: ['container', 'required'],
        },
        result: fileSchema,
      },
    },
  }
}

async function loadGeneratedFileClient(clientSource: string): Promise<GeneratedClientModule> {
  const dir = mkdtempSync(join(tmpdir(), 'elarion-rpc-file-client-'))
  const jsSource = ts.transpileModule(clientSource, {
    compilerOptions: {
      module: ts.ModuleKind.ES2022,
      target: ts.ScriptTarget.ES2022,
    },
  }).outputText

  writeFileSync(join(dir, 'rpc-client.mjs'), jsSource, 'utf-8')
  // Schemas validate the user-facing shape: a required File on params, a File as the result (the client
  // encodes params after validation and decodes results before validation).
  writeFileSync(join(dir, 'rpc-schemas.js'), [
    'export const rpcParamsSchemas = {',
    "  'files.roundTrip': {",
    '    parse(value) {',
    "      if (typeof value !== 'object' || value === null) throw new Error('Expected params object')",
    "      if (!(value.required instanceof File)) throw new Error('Expected required to be a File')",
    '      return value',
    '    }',
    '  },',
    '}',
    '',
    'export const rpcErrorDataSchemas = {}',
    '',
    'export const rpcResultSchemas = {',
    "  'files.roundTrip': {",
    '    parse(value) {',
    "      if (!(value instanceof File)) throw new Error('Expected a File result')",
    '      return value',
    '    }',
    '  },',
    '}',
    '',
  ].join('\n'), 'utf-8')

  return await import(pathToFileURL(join(dir, 'rpc-client.mjs')).href) as GeneratedClientModule
}

interface StartAdapterModule {
  createStartRpcApi(options: {
    url: string
    forwardHeaders?: readonly string[]
    headers?: HeadersInit | (() => HeadersInit | Promise<HeadersInit>)
  }): { headersFor(): Promise<HeadersInit> }

  forwardRequestHeaders(names: readonly string[]): HeadersInit

  forwardRequestCookie(): HeadersInit

  ssrStatusFor(error: unknown, options?: { classify?: (error: unknown) => number | undefined }): number | undefined

  withResponseStatus<TResult extends Response | { response: Response }>(
    result: TResult,
    status: number,
    headers?: HeadersInit,
  ): TResult
}

// Loads the generated start-adapter.ts against stand-ins for its imports: `@tanstack/react-start` runs the
// `.server(...)` or `.client(...)` implementation for the given environment (what the Start compiler leaves in
// that bundle), `@tanstack/react-start/server` serves `requestHeaders`, and the core client's `createRpcApi`
// records its options so a test can resolve the headers a call would send.
async function loadGeneratedStartAdapter(
  requestHeaders: Record<string, string>,
  environment: 'server' | 'client' = 'server'
): Promise<{ module: StartAdapterModule; dir: string; receivedOptions(): Record<string, unknown> }> {
  const generated = generateRpcClientFiles(rpcClientTestSchema(), {framework: 'tanstack-start'})
  const dir = mkdtempSync(join(tmpdir(), 'elarion-start-adapter-'))
  const jsSource = ts.transpileModule(generated.frameworkAdapterSource as string, {
    compilerOptions: {
      module: ts.ModuleKind.ES2022,
      target: ts.ScriptTarget.ES2022,
    },
  }).outputText
    .replace("from '@tanstack/react-start/server'", "from './react-start-server.mjs'")
    .replace("from '@tanstack/react-start'", "from './react-start.mjs'")
    .replace("from './rpc-client.js'", "from './rpc-client.mjs'")

  writeFileSync(join(dir, 'start-adapter.mjs'), jsSource, 'utf-8')
  writeFileSync(join(dir, 'react-start.mjs'), [
    'export function createIsomorphicFn() {',
    '  return {',
    '    server(serverImpl) {',
    '      return {',
    `        client: (clientImpl) => ${environment === 'server' ? 'serverImpl' : 'clientImpl'},`,
    '      }',
    '    },',
    '  }',
    '}',
    '',
  ].join('\n'), 'utf-8')
  writeFileSync(join(dir, 'react-start-server.mjs'), [
    `const requestHeaders = ${JSON.stringify(requestHeaders)}`,
    'export function getRequestHeader(name) {',
    '  return requestHeaders[name.toLowerCase()]',
    '}',
    '',
  ].join('\n'), 'utf-8')
  writeFileSync(join(dir, 'rpc-client.mjs'), [
    // Kept on a per-directory global: the test runner may load this module once for the adapter and once for the
    // test, and a module-level binding would then be a different instance.
    // The error types and their recognisers are the real generated ones.
    "export { isServiceUnavailable, RpcError, RpcTransportError } from './rpc-client-real.mjs'",
    "import * as real from './rpc-client-real.mjs'",
    `globalThis[${JSON.stringify(dir + ':core')}] = real`,
    `export function createRpcApi(options) {`,
    `  globalThis[${JSON.stringify(dir)}] = options`,
    "  return { headersFor: () => options.headers({ methods: ['math.add'] }) }",
    '}',
    '',
  ].join('\n'), 'utf-8')

  writeFileSync(join(dir, 'rpc-client-real.mjs'), ts.transpileModule(generated.clientSource, {
    compilerOptions: {module: ts.ModuleKind.ES2022, target: ts.ScriptTarget.ES2022},
  }).outputText.replace("from './rpc-schemas.js'", "from './rpc-schemas.mjs'"), 'utf-8')
  writeFileSync(join(dir, 'rpc-schemas.mjs'),
    'export const rpcParamsSchemas = {}\nexport const rpcResultSchemas = {}\nexport const rpcErrorDataSchemas = {}\n', 'utf-8')

  const module = await import(pathToFileURL(join(dir, 'start-adapter.mjs')).href) as StartAdapterModule
  return {
    module,
    dir,
    receivedOptions: () => (globalThis as unknown as Record<string, Record<string, unknown>>)[dir],
  }
}

async function loadGeneratedClient(clientSource: string): Promise<GeneratedClientModule> {
  const dir = mkdtempSync(join(tmpdir(), 'elarion-rpc-client-'))
  const jsSource = ts.transpileModule(clientSource, {
    compilerOptions: {
      module: ts.ModuleKind.ES2022,
      target: ts.ScriptTarget.ES2022,
    },
  }).outputText

  writeFileSync(join(dir, 'rpc-client.mjs'), jsSource, 'utf-8')
  writeFileSync(join(dir, 'rpc-schemas.js'), [
    'function numberSchema() {',
    '  return {',
    '    parse(value) {',
    "      if (typeof value !== 'number') throw new Error('Expected number')",
    '      return value',
    '    }',
    '  }',
    '}',
    '',
    'function userSchema() {',
    '  return {',
    '    parse(value) {',
    "      if (typeof value !== 'object' || value === null || Array.isArray(value)) throw new Error('Expected object')",
    '      return value',
    '    }',
    '  }',
    '}',
    '',
    'function mathAddParamsSchema() {',
    '  return {',
    '    parse(value) {',
    "      if (typeof value !== 'object' || value === null || Array.isArray(value)) throw new Error('Expected params object')",
    "      if (typeof value.left !== 'number' || typeof value.right !== 'number') throw new Error('Expected numeric left and right')",
    '      return value',
    '    }',
    '  }',
    '}',
    '',
    'function userGetParamsSchema() {',
    '  return {',
    '    parse(value) {',
    "      if (typeof value !== 'object' || value === null || typeof value.id !== 'string') throw Object.assign(new Error('Expected string id'), { issues: [{ path: ['id'], message: 'Expected string id' }] })",
    '      return value',
    '    }',
    '  }',
    '}',
    '',
    'export const rpcParamsSchemas = {',
    "  'math.add': mathAddParamsSchema(),",
    "  'user.get': userGetParamsSchema(),",
    '}',
    '',
    'export const rpcErrorDataSchemas = {',
    "  'math.add': { 'math.overflow': { safeParse: (v) => typeof v === 'object' && v !== null && typeof v.limit === 'number' ? { success: true } : { success: false, error: { message: 'limit must be a number' } } } },",
    '}',
    '',
    'export const rpcResultSchemas = {',
    "  'math.add': numberSchema(),",
    "  'user.get': userSchema(),",
    '}',
    '',
  ].join('\n'), 'utf-8')

  return await import(pathToFileURL(join(dir, 'rpc-client.mjs')).href) as GeneratedClientModule
}

// The two entry points of @tanstack/react-start the framework adapter imports, as declarations.
function tanstackStartStub(): Record<string, string> {
  return {
    'node_modules/@tanstack/react-start/package.json': JSON.stringify({
      name: '@tanstack/react-start',
      type: 'module',
      exports: {'.': {types: './index.d.ts'}, './server': {types: './server.d.ts'}},
    }),
    'node_modules/@tanstack/react-start/index.d.ts': [
      'export declare function createIsomorphicFn(): {',
      '  server<F extends (...args: any[]) => any>(fn: F): { client(fn: F): F }',
      '}',
      '',
    ].join('\n'),
    'node_modules/@tanstack/react-start/server.d.ts':
      'export declare function getRequestHeader(name: string): string | undefined\n',
  }
}

// Every file generated from `schema`, with the framework adapter, keyed by its file name.
function generatedSources(schema: RpcSchema): Record<string, string> {
  const generated = generateRpcClientFiles(schema, {framework: 'tanstack-start'})
  const files: Record<string, string> = {
    [generated.typesFileName]: generated.typesSource,
    [generated.schemasFileName]: generated.schemasSource,
    [generated.clientFileName]: generated.clientSource,
  }
  const optional: [string | undefined, string | undefined][] = [
    [generated.sessionClientFileName, generated.sessionClientSource],
    [generated.eventsClientFileName, generated.eventsClientSource],
    [generated.frameworkAdapterFileName, generated.frameworkAdapterSource],
  ]
  for (const [name, source] of optional) {
    if (name !== undefined && source !== undefined) files[name] = source
  }
  return files
}

// One schema that reaches every optional part of the output: events, decisions, files, uploads with their limits,
// limits with their messages, permission-scoped members, requirements, presets, sort keys and their families, constants,
// capabilities and the session client.
function everySurfaceSchema(): RpcSchema {
  const parts = [decisionTestSchema(), fileClientTestSchema(), uploadClientTestSchema(), sessionSchema()]
  const documents: RpcSchema['methods'] = {
    'documents.list': {
      params: {
        type: 'object',
        properties: {
          kind: {type: 'string', enum: ['tenant', 'property']},
          search: {type: ['string', 'null'], maxLength: 200, 'x-elarion-error-messages': {maxLength: 'Too long.'}},
          size: {type: 'integer', minimum: 1, maximum: 100},
          amount: {type: 'number', multipleOf: 0.01},
          status: {enum: ['Draft', 'Approved', null]},
          tags: {type: 'array', items: {type: 'string', minLength: 1}, maxItems: 5},
          owner: {type: ['object', 'null'], properties: {kind: {type: 'string'}}, required: ['kind']},
        },
      },
      result: {
        type: 'object',
        properties: {
          total: {type: 'integer'},
          balance: {type: ['number', 'null'], 'x-elarion-visible-with': ['settings.read', 'banking.read']},
        },
        required: ['total'],
      },
      readOnly: true,
      resources: ['documents'],
      tags: {area: 'archive'},
      requires: {
        authenticated: true,
        permissions: ['documents.list'],
        anyOfPermissions: [['documents.read', 'settings.read']],
        roles: ['clerk'],
        memberPermissions: [
          {member: ['kind'], permissions: {tenant: 'tenants.read', property: 'properties.read'}, anyOf: ['settings.read']},
          {member: ['owner', 'kind'], permissions: {property: 'properties.write'}},
        ],
        serverChecks: true,
      },
      presets: {approved: {status: 'Approved', size: 50}},
      sortKeys: [
        {key: 'createdAt', direction: 'descending', default: true},
        {key: 'number', direction: 'ascending'},
      ],
      maxSortLevels: 2,
      sortKeyFamilies: [{prefix: 'field:', direction: 'ascending'}],
    },
    'documents.upload': {
      params: {
        type: 'object',
        properties: {
          statement: {
            type: 'string',
            'x-elarion-upload': true,
            'x-elarion-max-bytes': 1024,
            'x-elarion-content-types': ['text/csv', 'Application/XML; charset=utf-8'],
          },
          workbook: {type: ['string', 'null'], 'x-elarion-upload': true, 'x-elarion-file-extensions': ['.xlsx']},
        },
        required: ['statement'],
      },
      result: {type: 'integer'},
      idempotent: true,
      errors: {
        'documents.duplicate': {kind: 'conflict', data: {type: 'object', properties: {id: {type: 'string'}}, required: ['id']}},
      },
    },
  }
  return {
    ...parts[0],
    methods: Object.assign({}, ...parts.map((part) => part.methods), documents),
    capabilities: {
      modules: {Documents: {features: ['bulk-import']}},
      permissions: [{permission: 'documents.list', resource: 'documents', verb: 'list'}],
      roles: ['clerk'],
    },
    constants: {documents: {maxTags: 5, kinds: ['tenant', 'property'], archived: false}},
  }
}

// A success answer: the result DTO as the body.
function jsonResponse(body: unknown): Response {
  return new Response(JSON.stringify(body), {
    status: 200,
    headers: {'Content-Type': 'application/json'},
  })
}

// An error answer: a problem details body (RFC 9457) with the status.
function problemResponse(status: number, problem: Record<string, unknown>, statusText = ''): Response {
  return new Response(JSON.stringify({status, ...problem}), {
    status,
    statusText,
    headers: {'Content-Type': 'application/problem+json'},
  })
}

describe('generated output under the stricter compiler flags', () => {
  // Flags an application may turn on beside strict; the generated files sit in its source tree and are checked with it.
  const stricter = {exactOptionalPropertyTypes: true, noUncheckedIndexedAccess: true}
  const billingSchema = () => JSON.parse(readFileSync(
    new URL('../../../samples/Billing/rpc-schema.json', import.meta.url), 'utf-8')) as RpcSchema

  it.each([
    ['the Billing sample schema', billingSchema],
    ['a schema with every optional part', everySurfaceSchema],
  ])('type-checks the files of %s under strict, and with exactOptionalPropertyTypes and noUncheckedIndexedAccess',
    (_, schema) => {
      const files = {...generatedSources(schema()), ...tanstackStartStub()}

      expect(typeCheck(files)).toEqual([])
      expect(typeCheck(files, stricter)).toEqual([])
    }, 120_000)
})

describe('current answers (spec 0150, FR-011)', () => {
  // The value is the page's, so every test of this file that called a command left one behind.
  beforeEach(() => {
    delete (globalThis as unknown as Record<symbol, unknown>)[Symbol.for('elarion.currentAnswersUntil')]
  })
  afterEach(() => {
    vi.useRealTimers()
  })

  // One module's client: the cache mode of every request it sent, by method.
  async function client(sent: [string, RequestCache | undefined][], answer = async (): Promise<Response> => jsonResponse(3)) {
    const schema = rpcClientTestSchema()
    schema.methods['user.get'].readOnly = true
    const generated = await loadGeneratedClient(generateRpcClientFiles(schema).clientSource)
    return generated.createRpcClient({
      fetch: async (input, init) => {
        const method = input.toString().split('/').at(-1)!
        sent.push([method, init?.cache])
        return method === 'user.get' ? jsonResponse({id: 'u', name: 'n'}) : answer()
      },
    })
  }

  it('asks with every query for five seconds after a command, from every client of the page', async () => {
    vi.useFakeTimers({toFake: ['Date']})
    const sent: [string, RequestCache | undefined][] = []
    const [one, other] = [await client(sent), await client(sent)]

    await one.call('user.get', {id: 'u'})
    await one.call('math.add', {left: 1, right: 2})
    await one.call('user.get', {id: 'u'})
    await other.call('user.get', {id: 'u'})
    vi.setSystemTime(Date.now() + 4_900)
    await other.call('user.get', {id: 'u'})
    vi.setSystemTime(Date.now() + 200)
    await other.call('user.get', {id: 'u'})

    expect(sent).toEqual([
      ['user.get', undefined],
      ['math.add', undefined],
      ['user.get', 'no-cache'],
      ['user.get', 'no-cache'],
      ['user.get', 'no-cache'],
      ['user.get', undefined],
    ])
  })

  it('asks after a command that failed too, and stops when the clock is set back', async () => {
    vi.useFakeTimers({toFake: ['Date']})
    const sent: [string, RequestCache | undefined][] = []
    const one = await client(sent, async () => {
      throw new TypeError('Failed to fetch')
    })

    await expect(one.call('math.add', {left: 1, right: 2})).rejects.toThrow('Failed to fetch')
    await one.call('user.get', {id: 'u'})
    vi.setSystemTime(Date.now() - 60 * 60 * 1000)
    await one.call('user.get', {id: 'u'})

    expect(sent.map(([, cache]) => cache)).toEqual([undefined, 'no-cache', undefined])
  })

  it('asks after an event and after the connection, already in the handlers they call', async () => {
    vi.useFakeTimers({toFake: ['Date']})
    const sent: [string, RequestCache | undefined][] = []
    const rpc = await client(sent)
    const eventsModule = await loadGeneratedEventsClient(generateRpcClientFiles(eventsTestSchema()).eventsClientSource as string)
    const server = new FakeEventServer()
    const events = eventsModule.createElarionEvents({url: '/events', fetch: server.fetch})
    const query = () => void rpc.call('user.get', {id: 'u'})
    events.$client.onConnected(query)
    events['invoicing']['invoiceChanged'].subscribe(query)
    await settle()

    await server.connections[0].emit('elarion.connected', '')
    vi.setSystemTime(Date.now() + 6_000)
    await server.connections[0].emit('elarion.keepAlive', '')
    query()
    await server.connections[0].emit('invoicing.invoiceChanged', JSON.stringify({invoiceId: 'inv-1'}))
    events.$client.close()

    expect(sent.map(([, cache]) => cache)).toEqual(['no-cache', undefined, 'no-cache'])
  })

  // What a page does is the business of fetch: it adds the header itself, after the CORS check.
  it('reaches the server as Cache-Control', async () => {
    const seen: [string | undefined, string | undefined][] = []
    const server = createServer((request, response) => {
      seen.push([request.method, request.headers['cache-control']])
      request.resume()
      response.setHeader('Content-Type', 'application/json')
      response.end(request.url?.endsWith('math.add') ? '3' : '{"id":"u","name":"n"}')
    })
    await new Promise<void>((listening) => server.listen(0, '127.0.0.1', listening))
    try {
      const schema = rpcClientTestSchema()
      schema.methods['user.get'].readOnly = true
      const generated = await loadGeneratedClient(generateRpcClientFiles(schema).clientSource)
      const url = `http://127.0.0.1:${(server.address() as AddressInfo).port}/rpc`

      for (const queryMethod of ['QUERY', 'POST'] as const) {
        const rpc = generated.createRpcClient({url, queryMethod})
        await rpc.call('math.add', {left: 1, right: 2})
        await rpc.call('user.get', {id: 'u'})
      }
    } finally {
      server.close()
    }

    expect(seen).toEqual([['POST', undefined], ['QUERY', 'max-age=0'], ['POST', undefined], ['POST', 'max-age=0']])
  })
})

describe('client events (ADR-0043)', () => {
  it('emits the events client and payload schemas when the schema declares events', () => {
    const generated = generateRpcClientFiles(eventsTestSchema())

    expect(generated.eventsClientFileName).toBe('events-client.ts')
    const source = generated.eventsClientSource as string
    expect(source).toContain('ElarionEventTopicApi<"invoicing.invoiceChanged">')
    expect(source).toContain('"invoicing.invoiceChanged",')
    expect(generated.schemasSource).toContain('export const rpcEventPayloadSchemas = {')
    expect(generated.schemasSource).toContain('"invoicing.invoiceChanged"')
  })

  it('omits the events client and stays byte-identical when the schema declares no events', () => {
    const without = generateRpcClientFiles(rpcClientTestSchema())
    const withEmptyEvents = generateRpcClientFiles({...rpcClientTestSchema(), events: {}})

    expect(without.eventsClientSource).toBeUndefined()
    expect(withEmptyEvents.eventsClientSource).toBeUndefined()
    expect(withEmptyEvents.typesSource).toBe(without.typesSource)
    expect(withEmptyEvents.schemasSource).toBe(without.schemasSource)
    expect(withEmptyEvents.clientSource).toBe(without.clientSource)
  })

  it('subscribes over one connection, validates payloads, and dispatches to typed handlers', async () => {
    const generated = generateRpcClientFiles(eventsTestSchema())
    const eventsModule = await loadGeneratedEventsClient(generated.eventsClientSource as string)
    const server = new FakeEventServer()
    const events = eventsModule.createElarionEvents({url: '/events', fetch: server.fetch})

    const received: unknown[] = []
    let connectedCount = 0
    events.$client.onConnected(() => {
      connectedCount += 1
    })
    const unsubscribe = events['invoicing']['invoiceChanged'].subscribe((payload) => received.push(payload))

    await settle()
    expect(server.connections).toHaveLength(1)
    const decodedUrl = decodeURIComponent(server.connections[0].url)
    expect(decodedUrl).toContain('subscriptions=')
    expect(decodedUrl).toContain('"topic":"invoicing.invoiceChanged"')
    expect(server.connections[0].headers.get('Accept')).toBe('text/event-stream')
    expect(server.connections[0].init.cache).toBe('no-store')

    await server.connections[0].emit('elarion.connected', '')
    expect(connectedCount).toBe(1)

    await server.connections[0].emit('invoicing.invoiceChanged', JSON.stringify({invoiceId: 'inv-1'}))
    expect(received).toEqual([{invoiceId: 'inv-1'}])

    // Dropping the last subscription closes the connection without opening a new one.
    unsubscribe()
    await settle()
    expect(server.connections[0].aborted).toBe(true)
    expect(server.connections).toHaveLength(1)
  })

  it('sends the headers on every connection, read again for each, so a refreshed bearer token goes along', async () => {
    const generated = generateRpcClientFiles(eventsTestSchema())
    const eventsModule = await loadGeneratedEventsClient(generated.eventsClientSource as string)
    const server = new FakeEventServer()
    let token = 'first'
    const events = eventsModule.createElarionEvents({
      url: 'https://api.example.com/events',
      fetch: server.fetch,
      headers: async () => ({Authorization: `Bearer ${token}`}),
      credentials: 'include',
      reconnectDelay: () => 0,
    })
    events['invoicing']['invoiceChanged'].subscribe(() => {
    })
    await settle()

    expect(server.connections[0].headers.get('Authorization')).toBe('Bearer first')
    expect(server.connections[0].init.credentials).toBe('include')
    expect(server.connections[0].url).not.toContain('first')

    // The server ends the stream when the token that opened it expires; the client connects again with the new one.
    token = 'second'
    server.connections[0].end()
    await settle()

    expect(server.connections).toHaveLength(2)
    expect(server.connections[1].headers.get('Authorization')).toBe('Bearer second')
  })

  it('drops invalid payloads and reports them via onEventError', async () => {
    const generated = generateRpcClientFiles(eventsTestSchema())
    const eventsModule = await loadGeneratedEventsClient(generated.eventsClientSource as string)
    const server = new FakeEventServer()
    const errors: Array<{ topic: string; error: unknown }> = []
    const events = eventsModule.createElarionEvents({
      url: '/events',
      fetch: server.fetch,
      onEventError: (topic, error) => errors.push({topic, error}),
    })

    const received: unknown[] = []
    events['invoicing']['invoiceChanged'].subscribe((payload) => received.push(payload))
    await settle()

    await server.connections[0].emit('invoicing.invoiceChanged', JSON.stringify({wrong: true}))

    expect(received).toEqual([])
    expect(errors).toHaveLength(1)
    expect(errors[0].topic).toBe('invoicing.invoiceChanged')
  })

  it('reads the event stream format: CRLF, LF and CR line ends split across chunks, comments, multi-line data', async () => {
    const generated = generateRpcClientFiles(eventsTestSchema())
    const eventsModule = await loadGeneratedEventsClient(generated.eventsClientSource as string)
    const server = new FakeEventServer()
    const events = eventsModule.createElarionEvents({url: '/events', fetch: server.fetch, validateEvents: false})
    const received: unknown[] = []
    events['invoicing']['invoiceChanged'].subscribe((payload) => received.push(payload))
    await settle()
    const connection = server.connections[0]

    await connection.write(': keep-alive comment\r\nevent: invoicing.invoiceChanged\r')
    await connection.write('\ndata: {"invoiceId":\rdata: "inv-1"}\r')
    await connection.write('\r')
    expect(received).toEqual([])
    await connection.write('event: invoicing.invoiceChanged\ndata:{"invoiceId":"inv-2"}\n\n')
    // An event of a topic the connection did not subscribe, and one without a data line, are not handed on.
    await connection.write('event: other.topic\ndata: {}\n\nevent: invoicing.invoiceChanged\n\n')

    expect(received).toEqual([{invoiceId: 'inv-1'}, {invoiceId: 'inv-2'}])
  })

  it('reconnects with the resource scope when a resource subscription is added', async () => {
    const generated = generateRpcClientFiles(eventsTestSchema())
    const eventsModule = await loadGeneratedEventsClient(generated.eventsClientSource as string)
    const server = new FakeEventServer()
    const events = eventsModule.createElarionEvents({url: '/events', fetch: server.fetch})

    events['invoicing']['invoiceChanged'].subscribe(() => {
    })
    await settle()
    expect(server.connections).toHaveLength(1)

    events.$client.subscribe('invoicing.invoiceChanged', {resource: 'customer:42'}, () => {
    })
    await settle()

    expect(server.connections).toHaveLength(2)
    expect(server.connections[0].aborted).toBe(true)
    expect(decodeURIComponent(server.connections[1].url)).toContain('"resource":"customer:42"')
  })

  it('connects again after a refused connection, backing off until the server says it is connected', async () => {
    const generated = generateRpcClientFiles(eventsTestSchema())
    const eventsModule = await loadGeneratedEventsClient(generated.eventsClientSource as string)
    const server = new FakeEventServer()
    const attempts: number[] = []
    const events = eventsModule.createElarionEvents({
      url: '/events',
      fetch: server.fetch,
      reconnectDelay: (attempt) => {
        attempts.push(attempt)
        return 0
      },
    })
    let connectedCount = 0
    events.$client.onConnected(() => {
      connectedCount += 1
    })

    // A 401 until a token is refreshed, then a login page: neither is an event stream.
    server.refusals.push(
      () => new Response(null, {status: 401}),
      () => new Response('<html></html>', {status: 200, headers: {'Content-Type': 'text/html'}}))
    events['invoicing']['invoiceChanged'].subscribe(() => {
    })
    await settle()

    expect(attempts).toEqual([0, 1])
    expect(server.connections).toHaveLength(1)

    // Connecting again resets the backoff and tells the app to re-query.
    await server.connections[0].emit('elarion.connected', '')
    expect(connectedCount).toBe(1)
    server.connections[0].fail()
    await settle()
    expect(attempts).toEqual([0, 1, 0])
    expect(server.connections).toHaveLength(2)
  })

  // Spec 0141: the server ends the stream of a caller whose sign-in no longer holds, and answers 401 from then on.
  it('treats a stream that ended with the sign-in as an expired session: asks for the credential again and backs off', async () => {
    const generated = generateRpcClientFiles(eventsTestSchema())
    const eventsModule = await loadGeneratedEventsClient(generated.eventsClientSource as string)
    const server = new FakeEventServer()
    const attempts: number[] = []
    let credentials = 0
    const events = eventsModule.createElarionEvents({
      url: '/events',
      fetch: server.fetch,
      headers: () => ({Authorization: `Bearer ${++credentials}`}),
      reconnectDelay: (attempt) => {
        attempts.push(attempt)
        return 0
      },
    })
    const received: unknown[] = []
    events['invoicing']['invoiceChanged'].subscribe((payload) => {
      received.push(payload)
    })
    await settle()
    await server.connections[0].emit('elarion.connected', '')

    server.refusals.push(
      () => new Response(null, {status: 401}),
      () => new Response(null, {status: 401}))
    server.connections[0].end()
    await settle()

    expect(attempts).toEqual([0, 1, 2])
    // Signed in again, the page goes on with the subscriptions it had.
    expect(server.connections).toHaveLength(2)
    expect(server.connections[1].headers.get('Authorization')).toBe('Bearer 4')
    await server.connections[1].emit('invoicing.invoiceChanged', JSON.stringify({invoiceId: 'inv-1'}))
    expect(received).toEqual([{invoiceId: 'inv-1'}])
  })

  it('sends the id of the last event it received when it connects again', async () => {
    const generated = generateRpcClientFiles(eventsTestSchema())
    const eventsModule = await loadGeneratedEventsClient(generated.eventsClientSource as string)
    const server = new FakeEventServer()
    const events = eventsModule.createElarionEvents({url: '/events', fetch: server.fetch, reconnectDelay: () => 0})
    events['invoicing']['invoiceChanged'].subscribe(() => {
    })
    await settle()
    expect(server.connections[0].headers.has('Last-Event-ID')).toBe(false)

    await server.connections[0].emit('invoicing.invoiceChanged', JSON.stringify({invoiceId: 'inv-1'}), 'event-7')
    server.connections[0].end()
    await settle()

    expect(server.connections[1].headers.get('Last-Event-ID')).toBe('event-7')
  })

  it('cancels a pending reconnect when the client is closed', async () => {
    const generated = generateRpcClientFiles(eventsTestSchema())
    const eventsModule = await loadGeneratedEventsClient(generated.eventsClientSource as string)
    const server = new FakeEventServer()
    const events = eventsModule.createElarionEvents({url: '/events', fetch: server.fetch, reconnectDelay: () => 0})
    events['invoicing']['invoiceChanged'].subscribe(() => {
    })
    await settle()

    server.connections[0].fail()
    events.$client.close()
    await settle()

    expect(server.connections).toHaveLength(1)
  })
})

// The server side of the stream for the generated client: each fetch opens a connection the test writes events to, ends
// or fails; the next of `refusals` answers a connection instead.
class FakeEventServer {
  readonly connections: FakeEventConnection[] = []
  readonly refusals: Array<() => Response> = []

  readonly fetch = async (url: string, init: RequestInit): Promise<Response> => {
    const refusal = this.refusals.shift()
    if (refusal !== undefined) return refusal()
    const connection = new FakeEventConnection(url, init)
    this.connections.push(connection)
    return connection.response
  }
}

class FakeEventConnection {
  readonly response: Response
  aborted = false
  private stream!: ReadableStreamDefaultController<Uint8Array>

  constructor(readonly url: string, readonly init: RequestInit) {
    const body = new ReadableStream<Uint8Array>({
      start: (controller) => {
        this.stream = controller
      },
    })
    this.response = new Response(body, {status: 200, headers: {'Content-Type': 'text/event-stream; charset=utf-8'}})
    init.signal?.addEventListener('abort', () => {
      this.aborted = true
      this.fail()
    })
  }

  get headers(): Headers {
    return new Headers(this.init.headers)
  }

  async emit(type: string, data: string, id?: string): Promise<void> {
    await this.write(`event: ${type}\ndata: ${data}\n${id === undefined ? '' : `id: ${id}\n`}\n`)
  }

  async write(text: string): Promise<void> {
    this.stream.enqueue(new TextEncoder().encode(text))
    await settle()
  }

  // The server ends the stream.
  end(): void {
    this.stream.close()
  }

  // The connection breaks: the network, or the client's own abort.
  fail(): void {
    try {
      this.stream.error(new TypeError('network error'))
    } catch {
      // Already closed.
    }
  }
}

interface EventsTopicApiForTests {
  subscribe(handler: (payload: unknown) => void): () => void

  subscribe(options: { resource?: string }, handler: (payload: unknown) => void): () => void
}

interface EventsClientForTests {
  subscribe(topic: string, handler: (payload: unknown) => void): () => void

  subscribe(topic: string, options: { resource?: string }, handler: (payload: unknown) => void): () => void

  onConnected(handler: () => void): () => void

  close(): void
}

interface EventsClientModule {
  createElarionEvents(options: {
    url: string
    fetch?: (url: string, init: RequestInit) => Promise<Response>
    headers?: HeadersInit | (() => HeadersInit | Promise<HeadersInit>)
    credentials?: RequestCredentials
    validateEvents?: boolean
    onEventError?: (topic: string, error: unknown) => void
    reconnectDelay?: (attempt: number) => number
  }): { $client: EventsClientForTests } & Record<string, Record<string, EventsTopicApiForTests>>
}

function eventsTestSchema(): RpcSchema {
  return {
    methods: {
      'math.add': {
        params: {
          type: 'object',
          properties: {
            left: {type: 'number'},
            right: {type: 'number'},
          },
          required: ['left', 'right'],
        },
        result: {type: 'number'},
      },
    },
    events: {
      'invoicing.invoiceChanged': {
        payload: {
          type: 'object',
          properties: {
            invoiceId: {type: 'string'},
          },
          required: ['invoiceId'],
        },
      },
    },
  }
}

async function loadGeneratedEventsClient(eventsClientSource: string): Promise<EventsClientModule> {
  const dir = mkdtempSync(join(tmpdir(), 'elarion-events-client-'))
  const jsSource = ts.transpileModule(eventsClientSource, {
    compilerOptions: {
      module: ts.ModuleKind.ES2022,
      target: ts.ScriptTarget.ES2022,
    },
  }).outputText

  writeFileSync(join(dir, 'events-client.mjs'), jsSource, 'utf-8')
  // The payload-schema stub mirrors what the generated rpc-schemas.ts exports for the events block.
  writeFileSync(join(dir, 'rpc-schemas.js'), [
    'export const rpcEventPayloadSchemas = {',
    "  'invoicing.invoiceChanged': {",
    '    parse(value) {',
    "      if (typeof value !== 'object' || value === null || typeof value.invoiceId !== 'string') throw new Error('Expected invoiceId string')",
    '      return value',
    '    }',
    '  },',
    '}',
    '',
  ].join('\n'), 'utf-8')

  return await import(pathToFileURL(join(dir, 'events-client.mjs')).href) as EventsClientModule
}

// Lets the client's reads and the reconnects it schedules with a delay of 0 run.
async function settle(): Promise<void> {
  for (let turn = 0; turn < 5; turn += 1) await new Promise((resolve) => setTimeout(resolve, 0))
}

describe('uploaded files (ADR-0105)', () => {
  it('types upload members as File | Blob | UploadedFileRef in params and as the reference in results', () => {
    const generated = generateRpcClientFiles(uploadClientTestSchema())

    expect(generated.typesSource).toContain('export type UploadedFileRef = string')
    expect(generated.typesSource).toContain('statement: File | Blob | UploadedFileRef\n')
    expect(generated.typesSource).toContain('signature?: File | Blob | UploadedFileRef | null | undefined')
    expect(generated.typesSource).toContain('attachments: (File | Blob | UploadedFileRef)[]')
    expect(generated.typesSource).toContain('echo: UploadedFileRef\n')
    expect(generated.schemasSource).toContain('statement: z.union([z.instanceof(Blob), z.string()]),')
    expect(generated.schemasSource).toContain('signature: z.union([z.instanceof(Blob), z.string()]).nullish().optional(),')
    expect(generated.schemasSource).toContain('attachments: z.array(z.union([z.instanceof(Blob), z.string()])),')
    expect(generated.schemasSource).toContain('echo: z.string(),')
    expect(generated.clientSource).toContain("import type { RpcMethods, UploadedFileRef } from './rpc-types.js'")
    expect(generated.clientSource).toContain(
      "import { rpcErrorDataSchemas, rpcParamsSchemas, rpcResultSchemas, rpcUploadLimits } from './rpc-schemas.js'")
    expect(generated.clientSource).toContain('uploadFile(file: Blob, options?: RpcUploadFileOptions): Promise<UploadedFileRef>')
    expect(generated.clientSource).toContain("readonly $uploadFile: RpcClient['uploadFile']")
    // Every upload member, with or without declared limits, so the method/member pair of uploadFile is typed.
    expect(generated.schemasSource).toContain([
      'export const rpcUploadLimits = {',
      '  "statements.analyze": {',
      '    statement: {},',
      '    signature: {},',
      '    attachments: {},',
      '  },',
      '  "statements.commit": {',
      '    statement: {},',
      '  },',
      '} as const',
    ].join('\n'))
  })

  it('emits no upload runtime and stays byte-identical when the schema has no upload members', () => {
    const without = generateRpcClientFiles(fileClientTestSchema())
    const unmarked = fileClientTestSchema()
    const container = unmarked.methods['files.roundTrip'].params.properties?.container as JsonSchema
    container['x-elarion-upload'] = false
    const withUnmarked = generateRpcClientFiles(unmarked)

    expect(withUnmarked.typesSource).toBe(without.typesSource)
    expect(withUnmarked.schemasSource).toBe(without.schemasSource)
    expect(withUnmarked.clientSource).toBe(without.clientSource)
    expect(without.typesSource).not.toContain('UploadedFileRef')
    expect(without.clientSource).not.toContain('UploadedFileRef')
    expect(without.clientSource).not.toContain('stageUploadParams')
    expect(without.clientSource).not.toContain('uploadFile')
    expect(without.clientSource).not.toContain('RpcUploadLimitError')
    expect(without.schemasSource).not.toContain('rpcUploadLimits')
  })

  it('rejects an upload member inside a union case', () => {
    const schema = {
      methods: {
        'a.b': {
          params: {
            type: 'object',
            properties: {
              value: {anyOf: [{type: 'string', 'x-elarion-upload': true}, {type: 'integer'}]},
            },
          },
          result: {type: 'string'},
        },
      },
    } satisfies RpcSchema

    expect(() => generateRpcClientFiles(schema)).toThrow(/x-elarion-upload payloads inside an anyOf union/)
  })

  it('uploads File and Blob params to the direct-upload endpoint before the call and sends the references', async () => {
    const generated = generateRpcClientFiles(uploadClientTestSchema())
    const clientModule = await loadGeneratedUploadClient(generated.clientSource)
    const server = uploadServer()
    const rpc = clientModule.createRpcApi({
      url: 'https://example.test/rpc',
      fetch: server.fetch,
      headers: {Authorization: 'Bearer test'},
    })

    const statement = new File(['date;amount'], 'statement.csv', {type: 'text/csv'})
    const signature = new Blob([new Uint8Array([1, 2])])
    const result = await rpc.statements.analyze({
      statement,
      signature,
      attachments: [new File(['x'], 'a.pdf', {type: 'application/pdf'}), 'blob-earlier'],
      account: 'main',
    })

    expect(server.uploads.map((upload) => upload.url)).toEqual([
      'https://example.test/_elarion/blobs',
      'https://example.test/_elarion/blobs',
      'https://example.test/_elarion/blobs',
    ])
    expect(server.uploads[0]).toMatchObject({
      method: 'POST',
      contentType: 'text/csv',
      fileName: 'statement.csv',
      authorization: 'Bearer test',
      body: 'date;amount',
    })
    // A bare Blob has neither a name nor a type.
    expect(server.uploads[1]).toMatchObject({contentType: 'application/octet-stream', fileName: null})
    expect(server.uploads[2]).toMatchObject({contentType: 'application/pdf', fileName: 'a.pdf'})
    expect(server.calls[0].params).toEqual({
      statement: 'blob-1',
      signature: 'blob-2',
      attachments: ['blob-3', 'blob-earlier'],
      account: 'main',
    })
    expect(result).toEqual({echo: 'blob-1'})
  })

  it('exposes uploadFile, so a multi-step flow uploads once and passes the reference to every step', async () => {
    const generated = generateRpcClientFiles(uploadClientTestSchema())
    const clientModule = await loadGeneratedUploadClient(generated.clientSource)
    const server = uploadServer()
    const rpc = clientModule.createRpcApi({url: 'https://example.test/rpc', fetch: server.fetch})

    const reference = await rpc.$uploadFile(new Blob(['rows']), {fileName: 'named.csv'})
    await rpc.statements.analyze({statement: reference, attachments: [], account: 'main'})
    await rpc.statements.analyze({statement: reference, attachments: [], account: 'main'})

    expect(reference).toBe('blob-1')
    expect(server.uploads).toHaveLength(1)
    expect(server.uploads[0].fileName).toBe('named.csv')
    expect(server.calls.map((call) => (call.params as {statement: string}).statement)).toEqual(['blob-1', 'blob-1'])
  })

  it('sends a file name outside printable ASCII percent-encoded in the query instead of a header', async () => {
    const generated = generateRpcClientFiles(uploadClientTestSchema())
    const clientModule = await loadGeneratedUploadClient(generated.clientSource)
    const server = uploadServer()
    const absolute = clientModule.createRpcApi({url: 'https://example.test/rpc', fetch: server.fetch})
    const relative = clientModule.createRpcApi({url: '/rpc', fetch: server.fetch})

    await absolute.$uploadFile(new File(['x'], 'Kontoauszug März.csv', {type: 'text/csv'}))
    await relative.$uploadFile(new File(['x'], 'Kontoauszug März.csv', {type: 'text/csv'}))

    // Both are the form-encoded UTF-8 name ASP.NET Core decodes from the query.
    expect(server.uploads.map((upload) => upload.url)).toEqual([
      'https://example.test/_elarion/blobs?fileName=Kontoauszug+M%C3%A4rz.csv',
      '/_elarion/blobs?fileName=Kontoauszug%20M%C3%A4rz.csv',
    ])
    expect(server.uploads.map((upload) => upload.fileName)).toEqual([null, null])
  })

  it('names the upload policy and the record it is for in the query, after the file name', async () => {
    const generated = generateRpcClientFiles(uploadClientTestSchema())
    const clientModule = await loadGeneratedUploadClient(generated.clientSource)
    const server = uploadServer()
    const absolute = clientModule.createRpcApi({url: 'https://example.test/rpc', fetch: server.fetch})
    const relative = clientModule.createRpcApi({url: '/rpc', fetch: server.fetch})

    await absolute.$uploadFile(new File(['x'], 'März.eml'), {policy: 'mail.eml', resourceId: 'draft 1'})
    await relative.$uploadFile(new File(['x'], 'message.eml'), {policy: 'mail.eml'})

    expect(server.uploads.map((upload) => upload.url)).toEqual([
      'https://example.test/_elarion/blobs?fileName=M%C3%A4rz.eml&policy=mail.eml&resourceId=draft+1',
      '/_elarion/blobs?policy=mail.eml',
    ])
    expect(server.uploads[1].fileName).toBe('message.eml')
  })

  it('type-checks the upload policy options under NodeNext', () => {
    const generated = generateRpcClientFiles(uploadClientTestSchema())
    const usage = [
      "import { createRpcClient } from './rpc-client.js'",
      "import type { RpcUploadOptions } from './rpc-client.js'",
      '',
      "const client = createRpcClient({ url: 'https://example.test/rpc' })",
      'export async function run(file: File): Promise<string> {',
      "  const options: RpcUploadOptions = { policy: 'mail.eml', resourceId: 'draft-1' }",
      "  const reference = await client.uploadFile(file, { ...options, method: 'statements.analyze', member: 'statement' })",
      '  // @ts-expect-error a policy is named by its string name',
      '  await client.uploadFile(file, { policy: 1 })',
      '  return reference',
      '}',
      '',
    ].join('\n')
    // zod is no dependency of this package: a stub stands in for the schemas, with the upload members.
    const schemasStub = [
      'export const rpcParamsSchemas: Record<string, any> = {}',
      'export const rpcResultSchemas: Record<string, any> = {}',
      'export const rpcErrorDataSchemas: Record<string, Record<string, any>> = {}',
      "export const rpcUploadLimits = { 'statements.analyze': { statement: {} } } as const",
      '',
    ].join('\n')

    const diagnostics = typeCheck({
      'rpc-types.ts': generated.typesSource,
      'rpc-client.ts': generated.clientSource,
      'rpc-schemas.ts': schemasStub,
      'usage.ts': usage,
    })

    expect(diagnostics).toEqual([])
  })

  it('stays relative to the page for a relative RPC url, and honors a configured upload url', async () => {
    const generated = generateRpcClientFiles(uploadClientTestSchema())
    const clientModule = await loadGeneratedUploadClient(generated.clientSource)
    const server = uploadServer()

    await clientModule.createRpcApi({url: '/rpc', fetch: server.fetch}).$uploadFile(new Blob(['a']))
    await clientModule.createRpcApi({url: '/rpc', fetch: server.fetch, uploadUrl: '/app/_elarion/blobs'})
      .$uploadFile(new Blob(['b']))

    expect(server.uploads.map((upload) => upload.url)).toEqual(['/_elarion/blobs', '/app/_elarion/blobs'])
  })

  it('stages through a configured uploader with the call signal', async () => {
    const generated = generateRpcClientFiles(uploadClientTestSchema())
    const clientModule = await loadGeneratedUploadClient(generated.clientSource)
    const server = uploadServer()
    const abort = new AbortController()
    const seen: Array<{size: number; signal: AbortSignal | undefined}> = []
    const rpc = clientModule.createRpcApi({
      url: 'https://example.test/rpc',
      fetch: server.fetch,
      uploadFile: async (file, options) => {
        seen.push({size: file.size, signal: options.signal})
        return `custom-${seen.length}`
      },
    })

    await rpc.statements.analyze({statement: new Blob(['abc']), attachments: [], account: 'main'}, {signal: abort.signal})

    expect(seen).toEqual([{size: 3, signal: abort.signal}])
    expect(server.uploads).toHaveLength(0)
    expect((server.calls[0].params as {statement: string}).statement).toBe('custom-1')
  })

  it('fails the call with a transport error, without calling the method, when the upload is refused', async () => {
    const generated = generateRpcClientFiles(uploadClientTestSchema())
    const clientModule = await loadGeneratedUploadClient(generated.clientSource)
    const server = uploadServer({status: 413, body: 'too large'})
    const rpc = clientModule.createRpcApi({url: 'https://example.test/rpc', fetch: server.fetch})

    await expect(rpc.statements.analyze({statement: new Blob(['abc']), attachments: [], account: 'main'}))
      .rejects.toMatchObject({name: 'RpcTransportError', status: 413})
    expect(server.calls).toHaveLength(0)
  })

  it('stages uploads and encodes file payloads of one call together', async () => {
    const generated = generateRpcClientFiles(uploadClientTestSchema())
    const clientModule = await loadGeneratedUploadClient(generated.clientSource)
    const server = uploadServer()
    const rpc = clientModule.createRpcApi({url: 'https://example.test/rpc', fetch: server.fetch})

    await expect(rpc.statements.commit({
      statement: new Blob(['b']),
      logo: new File(['png'], 'logo.png', {type: 'image/png'}),
    })).resolves.toBe('ok')

    expect(server.calls).toEqual([{
      method: 'statements.commit',
      params: {
        statement: 'blob-1',
        logo: {contentType: 'image/png', fileName: 'logo.png', data: btoa('png')},
      },
    }])
  })

  it('uploads relative to the page when the client keeps the default url', async () => {
    const generated = generateRpcClientFiles(uploadClientTestSchema())
    const clientModule = await loadGeneratedUploadClient(generated.clientSource)
    const server = uploadServer()

    await clientModule.createRpcApi({fetch: server.fetch}).statements.analyze({
      statement: new Blob(['a']), attachments: [], account: 'main',
    })

    expect(server.uploads.map((upload) => upload.url)).toEqual(['/_elarion/blobs'])
    expect(server.calls.map((call) => call.method)).toEqual(['statements.analyze'])
  })
})

interface UploadClientModule {
  createRpcApi(options: {
    url?: string | URL
    fetch?: FetchLike
    headers?: HeadersInit
    validateParams?: boolean
    uploadFile?: (file: Blob, options: {fileName?: string; signal?: AbortSignal}) => Promise<string>
    uploadUrl?: string | URL
  }): UploadApiForTests

  RpcError: abstract new (...args: never[]) => Error
  RpcUploadLimitError: abstract new (...args: never[]) => Error
}

interface UploadApiForTests {
  statements: {
    analyze(params: unknown, options?: {signal?: AbortSignal}): Promise<unknown>
    commit(params: unknown): Promise<unknown>
  }
  $uploadFile(
    file: Blob,
    options?: {
      fileName?: string; signal?: AbortSignal; method?: string; member?: string; policy?: string; resourceId?: string
    }
  ): Promise<string>
}

interface RecordedUpload {
  url: string
  method: string | undefined
  contentType: string | null
  fileName: string | null
  authorization: string | null
  body: string
}

// A stand-in for the host: the direct-upload endpoint answers blob-1, blob-2, ... as text/plain (or the given
// failure), and each operation's URL echoes the first upload member of the params.
function uploadServer(failure?: {status: number; body: string}): {
  fetch: FetchLike
  uploads: RecordedUpload[]
  calls: Array<{method: string; params: unknown}>
} {
  const uploads: RecordedUpload[] = []
  const calls: Array<{method: string; params: unknown}> = []
  const fetch: FetchLike = async (input, init) => {
    const url = input.toString()
    if (url.includes('_elarion/blobs')) {
      const headers = new Headers(init?.headers)
      uploads.push({
        url,
        method: init?.method,
        contentType: headers.get('content-type'),
        fileName: headers.get('x-elarion-file-name'),
        authorization: headers.get('authorization'),
        body: await new Response(init?.body).text(),
      })
      return failure === undefined
        ? new Response(`blob-${uploads.length}\n`, {status: 200, headers: {'Content-Type': 'text/plain'}})
        : new Response(failure.body, {status: failure.status})
    }

    const method = url.slice(url.lastIndexOf('/') + 1)
    const params = JSON.parse(String(init?.body)) as {statement?: unknown}
    calls.push({method, params})
    return jsonResponse(method === 'statements.analyze' ? {echo: params.statement} : 'ok')
  }

  return {fetch, uploads, calls}
}

function uploadClientTestSchema(): RpcSchema {
  const upload = {type: 'string', 'x-elarion-upload': true} satisfies JsonSchema
  return {
    methods: {
      'statements.analyze': {
        params: {
          type: 'object',
          properties: {
            statement: upload,
            signature: {type: ['string', 'null'], 'x-elarion-upload': true},
            attachments: {type: 'array', items: upload},
            account: {type: 'string'},
          },
          required: ['statement', 'attachments', 'account'],
        },
        result: {
          type: 'object',
          properties: {echo: upload},
          required: ['echo'],
        },
      },
      'statements.commit': {
        params: {
          type: 'object',
          properties: {
            statement: upload,
            logo: {
              type: 'object',
              'x-elarion-file': true,
              properties: {
                contentType: {type: 'string'},
                fileName: {type: 'string'},
                data: {type: 'string', format: 'byte'},
              },
              required: ['contentType', 'data'],
            },
          },
          required: ['statement'],
        },
        result: {type: 'string'},
      },
    },
  }
}

// Loads the generated client over pass-through Zod schemas (params validation runs before the upload, so it sees the
// File/Blob values) and the generated rpcUploadLimits of `schemasSource`, the one block of it that needs no Zod.
async function loadGeneratedUploadClient(clientSource: string, schemasSource?: string): Promise<UploadClientModule> {
  const dir = mkdtempSync(join(tmpdir(), 'elarion-rpc-upload-client-'))
  const transpile = (source: string) => ts.transpileModule(source, {
    compilerOptions: {
      module: ts.ModuleKind.ES2022,
      target: ts.ScriptTarget.ES2022,
    },
  }).outputText

  const uploadLimits = schemasSource === undefined
    ? 'export const rpcUploadLimits = {}'
    : transpile(/export const rpcUploadLimits = [\s\S]*?\n} as const\n/.exec(schemasSource)?.[0] ?? '')
  writeFileSync(join(dir, 'rpc-client.mjs'), transpile(clientSource), 'utf-8')
  writeFileSync(join(dir, 'rpc-schemas.js'), [
    'const passThrough = { parse: (value) => value }',
    'const methods = new Proxy({}, { get: () => passThrough })',
    'export const rpcParamsSchemas = methods',
    'export const rpcResultSchemas = methods',
    'export const rpcErrorDataSchemas = {}',
    uploadLimits,
    '',
  ].join('\n'), 'utf-8')

  return await import(pathToFileURL(join(dir, 'rpc-client.mjs')).href) as UploadClientModule
}

describe('client exports (ADR-0100)', () => {
  function exportsSchema(): RpcSchema {
    return {
      methods: {
        'invoices.list': {
          params: {
            type: 'object',
            properties: {
              toTransfer: {type: ['boolean', 'null']},
              status: {enum: ['Draft', 'Approved', null]},
              size: {type: 'integer', minimum: 1, maximum: 100},
              search: {type: ['string', 'null'], maxLength: 200},
              address: {
                type: 'object',
                properties: {street: {type: 'string', minLength: 1, maxLength: 80}, city: {type: 'string'}},
                required: ['street', 'city'],
              },
            },
          },
          result: {type: 'integer'},
          presets: {
            toTransfer: {toTransfer: true},
            notExported: {status: 'Approved', size: 50},
          },
          sortKeys: [
            {key: 'createdAt', direction: 'descending', default: true},
            {key: 'number', direction: 'ascending'},
          ],
          maxSortLevels: 3,
          sortKeyFamilies: [
            {prefix: 'field:', direction: 'descending'},
            {prefix: 'measure:', direction: 'ascending'},
          ],
        },
        'documents.upload': {
          params: {
            type: 'object',
            properties: {
              statement: {
                type: 'string',
                'x-elarion-upload': true,
                'x-elarion-max-bytes': 1024,
                'x-elarion-content-types': ['text/csv', 'Application/XML; charset=utf-8'],
              },
              receipts: {
                type: 'array',
                maxItems: 10,
                items: {type: 'string', 'x-elarion-upload': true, 'x-elarion-max-bytes': 2048},
              },
              workbook: {type: ['string', 'null'], 'x-elarion-upload': true, 'x-elarion-file-extensions': ['.xlsx', '.XLS']},
            },
            required: ['statement', 'receipts'],
          },
          result: {type: 'integer'},
        },
        'math.ping': {
          params: {type: 'object', properties: {}},
          result: {type: 'string'},
        },
      },
      constants: {
        billing: {maxReceipts: 10, currencies: ['EUR', 'CHF'], defaultStatus: 'Approved'},
        archive: {enabled: true},
      },
    }
  }

  it('exports every params limit by member path, with upload limits on the upload member', () => {
    const generated = generateRpcClientFiles(exportsSchema())

    expect(generated.schemasSource).toContain([
      'export const rpcLimits = {',
      '  "documents.upload": {',
      '    statement: {',
      '      maxBytes: 1024,',
      '      contentTypes: ["text/csv", "Application/XML; charset=utf-8"],',
      '    },',
      '    receipts: {',
      '      maxItems: 10,',
      '      items: {',
      '        maxBytes: 2048,',
      '      },',
      '    },',
      '    workbook: {',
      '      fileExtensions: [".xlsx", ".XLS"],',
      '    },',
      '  },',
      '  "invoices.list": {',
      '    size: {',
      '      minimum: 1,',
      '      maximum: 100,',
      '    },',
      '    search: {',
      '      maxLength: 200,',
      '    },',
      '    address: {',
      '      street: {',
      '        minLength: 1,',
      '        maxLength: 80,',
      '      },',
      '    },',
      '  },',
      '} as const',
      '',
      'export type RpcLimits = typeof rpcLimits',
    ].join('\n'))
    expect(generated.schemasSource).not.toContain('"math.ping": {\n    ')
    // The upload members alone, a list by its own path, for uploadFile(file, { method, member }).
    expect(generated.schemasSource).toContain([
      'export const rpcUploadLimits = {',
      '  "documents.upload": {',
      '    statement: {',
      '      maxBytes: 1024,',
      '      contentTypes: ["text/csv", "Application/XML; charset=utf-8"],',
      '    },',
      '    receipts: {',
      '      maxBytes: 2048,',
      '    },',
      '    workbook: {',
      '      fileExtensions: [".xlsx", ".XLS"],',
      '    },',
      '  },',
      '} as const',
      '',
      'export type RpcUploadLimits = typeof rpcUploadLimits',
    ].join('\n'))
  })

  it('exports presets typed as the method params, sort keys and module constants', () => {
    const generated = generateRpcClientFiles(exportsSchema())

    expect(generated.schemasSource).toContain("import { z } from 'zod'\nimport type { RpcMethods } from './rpc-types.js'\n")
    expect(generated.schemasSource).toContain([
      'export const rpcPresets: {',
      '  readonly "invoices.list": {',
      '    readonly notExported: RpcMethods["invoices.list"][\'params\']',
      '    readonly toTransfer: RpcMethods["invoices.list"][\'params\']',
      '  }',
      '} = {',
      '  "invoices.list": {',
      '    notExported: {',
      '      status: "Approved",',
      '      size: 50,',
      '    },',
      '    toTransfer: {',
      '      toTransfer: true,',
      '    },',
      '  },',
      '}',
    ].join('\n'))
    expect(generated.schemasSource).toContain([
      'export const rpcSortKeys = {',
      '  "invoices.list": [',
      '    {',
      '      key: "createdAt",',
      '      direction: "descending",',
      '      default: true,',
      '    },',
      '    {',
      '      key: "number",',
      '      direction: "ascending",',
      '      default: false,',
      '    },',
      '  ],',
      '} as const',
    ].join('\n'))
    expect(generated.schemasSource).toContain([
      'export const rpcMaxSortLevels = {',
      '  "invoices.list": 3,',
      '} as const',
    ].join('\n'))
    // Spec 0087, FR-013: the families of the sort map, after the level cap, for the methods that declare one.
    expect(generated.schemasSource).toContain([
      'export const rpcSortKeyFamilies = {',
      '  "invoices.list": [',
      '    {',
      '      prefix: "field:",',
      '      direction: "descending",',
      '    },',
      '    {',
      '      prefix: "measure:",',
      '      direction: "ascending",',
      '    },',
      '  ],',
      '} as const',
      '',
      'export type RpcSortKeyFamilies = typeof rpcSortKeyFamilies',
    ].join('\n'))
    expect(generated.schemasSource.indexOf('export const rpcMaxSortLevels'))
      .toBeLessThan(generated.schemasSource.indexOf('export const rpcSortKeyFamilies'))
    expect(generated.schemasSource.indexOf('export const rpcSortKeyFamilies'))
      .toBeLessThan(generated.schemasSource.indexOf('export const rpcConstants'))
    expect(generated.schemasSource).toContain([
      'export const rpcConstants = {',
      '  archive: {',
      '    enabled: true,',
      '  },',
      '  billing: {',
      '    currencies: ["EUR", "CHF"],',
    ].join('\n'))
    expect(generated.schemasSource).toContain('    defaultStatus: "Approved",\n    maxReceipts: 10,\n  },\n} as const')
  })

  it('rejects a file that breaks the declared upload limits before uploading it', () => {
    const generated = generateRpcClientFiles(exportsSchema())

    // The issue params carry the server's error code and the limit, for a Zod error map in the application's language.
    expect(generated.schemasSource).toContain(
      'statement: z.union([z.instanceof(Blob)'
      + '.refine((file) => file.size <= 1024, { message: "The file is larger than the accepted 1024 bytes.", '
      + 'params: {"code":"upload.too_large","maxBytes":1024} })'
      + '.refine((file) => ["text/csv","application/xml"].includes(((file.type || \'application/octet-stream\')'
      + '.split(\';\')[0] ?? \'\').trim().toLowerCase()), { message: "Files of this type are not accepted here; expected text/csv, '
      + 'Application/XML; charset=utf-8.", '
      + 'params: {"code":"upload.content_type","contentTypes":["text/csv","Application/XML; charset=utf-8"]} }), z.string()]),')
    expect(generated.schemasSource).toContain(
      'receipts: z.array(z.union([z.instanceof(Blob).refine((file) => file.size <= 2048, '
      + '{ message: "The file is larger than the accepted 2048 bytes.", '
      + 'params: {"code":"upload.too_large","maxBytes":2048} }), z.string()])).max(10),')
    // Extensions are compared lower-cased against the end of the name the uploader sends; a Blob has none.
    expect(generated.schemasSource).toContain(
      'workbook: z.union([z.instanceof(Blob).refine((file) => { const name = (file instanceof File ? file.name : \'\')'
      + '.toLowerCase(); return [".xlsx",".xls"].some((extension) => name.length > extension.length '
      + '&& name.endsWith(extension)) }, { message: "The file does not have an accepted extension; expected .xlsx, .XLS.", '
      + 'params: {"code":"upload.file_extension","fileExtensions":[".xlsx",".XLS"]} }), z.string()]).nullish().optional(),')
  })

  it('checks uploadFile against the declared limits of the method member it names, before uploading', async () => {
    const generated = generateRpcClientFiles(exportsSchema())
    const clientModule = await loadGeneratedUploadClient(generated.clientSource, generated.schemasSource)
    const server = uploadServer()
    const rpc = clientModule.createRpcApi({url: 'https://example.test/rpc', fetch: server.fetch})
    const refusal = async (upload: Promise<string>) => {
      const error = await upload.then(() => undefined, (rejected: unknown) => rejected)
      expect(error).toBeInstanceOf(clientModule.RpcUploadLimitError)
      expect(error).toBeInstanceOf(clientModule.RpcError)
      return error as {code: string; data: unknown; message: string; method: string; member: string; isValidation: boolean; status: number}
    }

    const tooLarge = await refusal(rpc.$uploadFile(new File(['x'.repeat(1025)], 'a.csv', {type: 'text/csv'}),
      {method: 'documents.upload', member: 'statement'}))
    expect(tooLarge).toMatchObject({
      code: 'upload.too_large',
      data: {maxBytes: 1024, length: 1025},
      message: 'The file is larger than the accepted 1024 bytes.',
      method: 'documents.upload',
      member: 'statement',
      status: 400,
      isValidation: true,
    })
    // An untyped Blob is the application/octet-stream the uploader sends.
    const untyped = await refusal(rpc.$uploadFile(new Blob(['a']), {method: 'documents.upload', member: 'statement'}))
    expect(untyped).toMatchObject({
      code: 'upload.content_type',
      data: {contentTypes: ['text/csv', 'Application/XML; charset=utf-8'], contentType: 'application/octet-stream'},
    })
    // A list member's limits apply to each of its files.
    expect(await refusal(rpc.$uploadFile(new Blob(['x'.repeat(2049)]), {method: 'documents.upload', member: 'receipts'})))
      .toMatchObject({code: 'upload.too_large', data: {maxBytes: 2048, length: 2049}})
    // The extension of the name the endpoint will store: the fileName option, else File.name, else "upload".
    expect(await refusal(rpc.$uploadFile(new File(['x'], 'book.csv'), {method: 'documents.upload', member: 'workbook'})))
      .toMatchObject({
        code: 'upload.file_extension',
        data: {fileExtensions: ['.xlsx', '.XLS'], fileName: 'book.csv'},
        message: 'The file \'book.csv\' does not have an accepted extension; expected .xlsx, .XLS.',
      })
    expect(await refusal(rpc.$uploadFile(new Blob(['x']), {method: 'documents.upload', member: 'workbook'})))
      .toMatchObject({code: 'upload.file_extension', data: {fileName: 'upload'}})
    expect(server.uploads).toHaveLength(0)

    // Fitting files upload: the media type case-insensitive with parameters ignored, the extension case-insensitive.
    await rpc.$uploadFile(new File(['a'], 'a.xml', {type: 'application/xml;charset=utf-8'}),
      {method: 'documents.upload', member: 'statement'})
    await rpc.$uploadFile(new File(['a'], 'Q3.XLSX'), {method: 'documents.upload', member: 'workbook'})
    await rpc.$uploadFile(new Blob(['a']), {method: 'documents.upload', member: 'workbook', fileName: 'named.xls'})
    // Without a method nothing is checked; validateParams: false turns the check off.
    await rpc.$uploadFile(new Blob(['x'.repeat(4096)]))
    await clientModule.createRpcApi({url: 'https://example.test/rpc', fetch: server.fetch, validateParams: false})
      .$uploadFile(new Blob(['x'.repeat(4096)]), {method: 'documents.upload', member: 'statement'})
    expect(server.uploads.map((upload) => upload.fileName)).toEqual(['a.xml', 'Q3.XLSX', 'named.xls', null, null])
  })

  function patternSchema(): RpcSchema {
    return {
      methods: {
        'properties.create': {
          params: {
            type: 'object',
            properties: {
              name: {type: 'string', maxLength: 200, minLength: 1, pattern: '^(?=[\\s\\S]*\\S)(?:[\\s\\S]*)$'},
              code: {type: 'string', pattern: '^(?:[A-Z]{3})$'},
              reference: {type: 'string', pattern: '^(?=[\\s\\S]*\\S)(?:[A-Z]{3})$'},
              address: {
                type: 'object',
                properties: {street: {type: 'string', maxLength: 80}, maxLength: {type: 'integer', minimum: 1}},
                required: ['street', 'maxLength'],
              },
              lines: {type: 'array', maxItems: 5, items: {type: 'object', properties: {amount: {type: 'number', minimum: 0}}}},
              note: {type: ['string', 'null']},
            },
            required: ['name', 'code', 'reference', 'address', 'lines'],
          },
          result: {type: 'string'},
        },
        'math.ping': {
          params: {type: 'object', properties: {}},
          result: {type: 'string'},
        },
      },
    }
  }

  it('reports a member\'s pattern anchored and a not-blank string as notBlank, apart from its pattern', () => {
    const generated = generateRpcClientFiles(patternSchema())

    expect(generated.schemasSource).toContain([
      '    name: {',
      '      minLength: 1,',
      '      maxLength: 200,',
      '      notBlank: true,',
      '    },',
      '    code: {',
      '      pattern: "^(?:[A-Z]{3})$",',
      '    },',
      '    reference: {',
      '      pattern: "^(?:[A-Z]{3})$",',
      '      notBlank: true,',
      '    },',
    ].join('\n'))
  })

  it('reads one member\'s limits by method and dotted path with rpcLimitsOf, and {} where none are declared', async () => {
    const generated = generateRpcClientFiles(patternSchema())
    const block = /export const rpcLimits = [\s\S]*?\nexport function rpcLimitsOf[\s\S]*?\n}\n/.exec(generated.schemasSource)?.[0]
    expect(block).toBeDefined()
    const dir = mkdtempSync(join(tmpdir(), 'elarion-rpc-limits-'))
    writeFileSync(join(dir, 'limits.mjs'), ts.transpileModule(block ?? '', {
      compilerOptions: {module: ts.ModuleKind.ES2022, target: ts.ScriptTarget.ES2022},
    }).outputText, 'utf-8')
    const {rpcLimitsOf} = await import(pathToFileURL(join(dir, 'limits.mjs')).href) as {
      rpcLimitsOf: (method: string, path: string) => Record<string, unknown>
    }

    expect(rpcLimitsOf('properties.create', 'name')).toEqual({minLength: 1, maxLength: 200, notBlank: true})
    expect(rpcLimitsOf('properties.create', 'reference')).toEqual({pattern: '^(?:[A-Z]{3})$', notBlank: true})
    expect(rpcLimitsOf('properties.create', 'address.street')).toEqual({maxLength: 80})
    // A member named like a keyword is a member, never a limit of its parent.
    expect(rpcLimitsOf('properties.create', 'address')).toEqual({})
    expect(rpcLimitsOf('properties.create', 'address.maxLength')).toEqual({minimum: 1})
    expect(rpcLimitsOf('properties.create', 'lines')).toEqual({maxItems: 5})
    expect(rpcLimitsOf('properties.create', 'lines.items.amount')).toEqual({minimum: 0})
    expect(rpcLimitsOf('properties.create', 'note')).toEqual({})
    expect(rpcLimitsOf('properties.create', 'name.maxLength')).toEqual({})
    expect(rpcLimitsOf('properties.create', 'toString')).toEqual({})
    expect(rpcLimitsOf('math.ping', 'name')).toEqual({})
  })

  it('type-checks rpcLimitsOf with the declared paths and any other string under NodeNext', () => {
    const generated = generateRpcClientFiles(patternSchema())
    const limits = /export const rpcLimits = [\s\S]*?\nexport function rpcLimitsOf[\s\S]*?\n}\n/.exec(generated.schemasSource)?.[0]
    const usage = [
      "import { rpcLimits, rpcLimitsOf } from './rpc-schemas.js'",
      "import type { RpcLimitPath, RpcMemberLimits } from './rpc-schemas.js'",
      '',
      "const name: RpcMemberLimits = rpcLimitsOf('properties.create', 'name')",
      "export const maxLength: number | undefined = name.maxLength",
      "export const notBlank: boolean | undefined = rpcLimitsOf('properties.create', 'reference').notBlank",
      "export const street: number = rpcLimits['properties.create'].address.street.maxLength",
      "export const anyMember = (member: string) => rpcLimitsOf('properties.create', member)",
      "const declared: RpcLimitPath<'properties.create'> = 'lines.items.amount'",
      '// @ts-expect-error a path that declares no limit is not a declared path',
      "const undeclared: RpcLimitPath<'properties.create'> = 'note'",
      '// @ts-expect-error a method the schema does not have',
      "rpcLimitsOf('properties.unknown', 'name')",
      'void declared',
      'void undeclared',
      '',
    ].join('\n')

    expect(typeCheck({
      'rpc-types.ts': generated.typesSource,
      'rpc-schemas.ts': `import type { RpcMethods } from './rpc-types.js'\n\n${limits ?? ''}`,
      'usage.ts': usage,
    })).toEqual([])
  })

  it('spec 0087, FR-013: types the sort key families as literals under NodeNext', () => {
    const generated = generateRpcClientFiles(exportsSchema())
    const usage = [
      "import { rpcSortKeyFamilies, type RpcSortKeyFamilies } from './rpc-schemas.js'",
      '',
      "export const prefix: 'field:' = rpcSortKeyFamilies['invoices.list'][0].prefix",
      "export const direction: 'ascending' = rpcSortKeyFamilies['invoices.list'][1].direction",
      "export const prefixes: readonly string[] = rpcSortKeyFamilies['invoices.list'].map((family) => family.prefix)",
      "export type Prefix = RpcSortKeyFamilies['invoices.list'][number]['prefix']",
      "export const both: Prefix[] = ['field:', 'measure:']",
      '// @ts-expect-error a prefix the method does not declare',
      "export const other: Prefix = 'custom:'",
      '// @ts-expect-error a method without a family',
      "export const none = rpcSortKeyFamilies['math.ping']",
      '',
    ].join('\n')

    expect(typeCheck({
      'rpc-types.ts': generated.typesSource,
      'rpc-schemas.ts': generated.schemasSource,
      'rpc-client.ts': generated.clientSource,
      'usage.ts': usage,
    })).toEqual([])
  }, 120_000)

  it('leaves the types and the client byte-identical, and emits no block for a schema without any', () => {
    const declared = generateRpcClientFiles(exportsSchema())
    const plain = exportsSchema()
    for (const method of Object.values(plain.methods)) {
      delete method.presets
      delete method.sortKeys
      delete method.maxSortLevels
      delete method.sortKeyFamilies
    }
    delete plain.constants
    const statement = plain.methods['documents.upload'].params.properties?.statement as JsonSchema
    delete statement['x-elarion-max-bytes']
    delete statement['x-elarion-content-types']
    const undeclared = generateRpcClientFiles(plain)

    expect(declared.typesSource).toBe(undeclared.typesSource)
    expect(declared.clientSource).toBe(undeclared.clientSource)
    expect(undeclared.schemasSource).not.toContain('rpcPresets')
    expect(undeclared.schemasSource).not.toContain('rpcSortKeys')
    expect(undeclared.schemasSource).not.toContain('rpcMaxSortLevels')
    expect(undeclared.schemasSource).not.toContain('rpcSortKeyFamilies')
    expect(undeclared.schemasSource).not.toContain('rpcConstants')
    expect(undeclared.schemasSource).toContain('statement: z.union([z.instanceof(Blob), z.string()]),')

    const limitFree = generateRpcClientFiles({
      methods: {'math.ping': {params: {type: 'object', properties: {name: {type: 'string'}}}, result: {type: 'string'}}},
    })
    expect(limitFree.schemasSource).not.toContain('rpcLimits')
    expect(limitFree.schemasSource).not.toContain('import type')
    expect(limitFree.schemasSource.endsWith('export type RpcErrorDataSchemas = typeof rpcErrorDataSchemas\n')).toBe(true)
  })
})

describe('a polymorphic record as a discriminated union (spec 0087)', () => {
  // What OperationSchemaExporter writes for a request with a member and a list member of an abstract record declared
  // [JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")] with the cases text (string), number (decimal) and date
  // (DateOnly). PolymorphicMemberSchemaTests in tests/Elarion.Tests exports it and checks it equals this file.
  const polymorphicSchema = (): RpcSchema => JSON.parse(readFileSync(
    new URL('./polymorphic-member-schema.json', import.meta.url), 'utf-8')) as RpcSchema

  it('FR-021: types the member as a union of one object type per case, the discriminator typed as its literal', () => {
    const generated = generateRpcClientFiles(polymorphicSchema())
    const union = [
      '{',
      '      kind: "text"',
      '      value: string',
      '    } | {',
      '      kind: "number"',
      '      value: number',
      '    } | {',
      '      kind: "date"',
      '      value: string',
      '    }',
    ].join('\n')

    expect(generated.typesSource).toContain(`    value: ${union}\n`)
    expect(generated.typesSource).toContain(`    values: (${union})[]\n`)
    expect(generated.typesSource).not.toContain('unknown')
    expect(generated.schemasSource).toContain([
      '    value: z.union([z.strictObject({',
      '      kind: z.literal("text"),',
      '      value: z.string(),',
      '    }), z.strictObject({',
      '      kind: z.literal("number"),',
      '      value: z.number(),',
      '    }), z.strictObject({',
      '      kind: z.literal("date"),',
      '      value: z.string(),',
      '    })]),',
    ].join('\n'))
    expect(generated.schemasSource).not.toContain('z.unknown()')
  })

  it('FR-021: narrows the union on the discriminator under NodeNext', () => {
    const files = generatedSources(polymorphicSchema())
    const usage = [
      "import type { RpcMethods } from './rpc-types.js'",
      '',
      "type FieldValue = RpcMethods['fields.save']['params']['value']",
      '',
      'export function display(field: FieldValue): string {',
      '  switch (field.kind) {',
      "    case 'text':",
      '      return field.value.toUpperCase()',
      "    case 'number':",
      '      return field.value.toFixed(2)',
      "    case 'date':",
      '      return field.value',
      '    default: {',
      '      const unreachable: never = field',
      '      return unreachable',
      '    }',
      '  }',
      '}',
      '',
      "export const values: RpcMethods['fields.save']['params']['values'] = [",
      "  { kind: 'text', value: 'Wien' },",
      "  { kind: 'number', value: 12.5 },",
      "  { kind: 'date', value: '2026-03-01' },",
      ']',
      '// @ts-expect-error a discriminator of no case',
      "export const unknownKind: FieldValue = { kind: 'yes', value: true }",
      '// @ts-expect-error a number case whose value is a string',
      "export const textNumber: FieldValue = { kind: 'number', value: '12' }",
      '// @ts-expect-error a case without its discriminator',
      "export const noKind: FieldValue = { value: 'Wien' }",
      '',
    ].join('\n')

    expect(typeCheck({...files, ...tanstackStartStub(), 'usage.ts': usage})).toEqual([])
  }, 120_000)

  it('FR-021: accepts a value of each case with Zod, and refuses an unknown kind and a number case holding a string', async () => {
    const generated = generateRpcClientFiles(polymorphicSchema())
    const {rpcParamsSchemas} = await importGeneratedSchemas(generated.schemasSource)
    const params = rpcParamsSchemas['fields.save']
    const text = {kind: 'text', value: 'Wien'}
    const number = {kind: 'number', value: 12.5}
    const date = {kind: 'date', value: '2026-03-01'}

    for (const value of [text, number, date]) {
      expect(params.safeParse({value, values: [text, number, date]}).success).toBe(true)
    }
    for (const value of [{kind: 'yes', value: true}, {kind: 'number', value: '12'}, {value: 'Wien'}]) {
      expect(params.safeParse({value, values: []}).success).toBe(false)
      expect(params.safeParse({value: text, values: [value]}).success).toBe(false)
    }
  })

  it('FR-020: renders const as its literal in TypeScript and as a z.literal, nullable as an enum is', async () => {
    const schema: RpcSchema = {
      methods: {
        'flags.set': {
          params: {
            type: 'object',
            properties: {
              name: {const: 'dark-mode'},
              version: {const: 2},
              on: {const: true},
              off: {const: null},
              scope: {type: ['string', 'null'], const: 'user'},
            },
            required: ['name', 'version', 'on', 'off'],
          },
          result: {type: 'string'},
        },
      },
    }

    const generated = generateRpcClientFiles(schema)

    expect(generated.typesSource).toContain([
      '    name: "dark-mode"',
      '    version: 2',
      '    on: true',
      '    off: null',
      '    scope?: "user" | null | undefined',
    ].join('\n'))
    expect(generated.schemasSource).toContain([
      '    name: z.literal("dark-mode"),',
      '    version: z.literal(2),',
      '    on: z.literal(true),',
      '    off: z.literal(null),',
      '    scope: z.literal("user").nullish().optional(),',
    ].join('\n'))
    const {rpcParamsSchemas} = await importGeneratedSchemas(generated.schemasSource)
    const valid = {name: 'dark-mode', version: 2, on: true, off: null, scope: 'user'}
    expect(rpcParamsSchemas['flags.set'].safeParse(valid).success).toBe(true)
    expect(rpcParamsSchemas['flags.set'].safeParse({...valid, scope: null}).success).toBe(true)
    expect(rpcParamsSchemas['flags.set'].safeParse({...valid, scope: undefined}).success).toBe(true)
    for (const invalid of [{name: 'light-mode'}, {version: 3}, {on: false}, {off: 0}, {scope: 'team'}]) {
      expect(rpcParamsSchemas['flags.set'].safeParse({...valid, ...invalid}).success).toBe(false)
    }
  })

  it('FR-020: refuses a const that is no scalar', () => {
    const schema: RpcSchema = {
      methods: {
        'flags.set': {
          params: {type: 'object', properties: {shape: {const: {a: 1}} as unknown as JsonSchema}},
          result: {type: 'string'},
        },
      },
    }

    expect(() => generateRpcClientFiles(schema)).toThrow(UnsupportedJsonSchemaError)
  })

  it('FR-022: generates the committed clients of a schema with neither const nor sort key families unchanged', async () => {
    const billing = generateFromCommittedSample('Billing.Web', 'Billing sample (rpc-schema.json)')
    const timeTracking = generateFromCommittedSample('suite/time-tracking/web', 'TimeTracking module (rpc-schema.json)', 'rpc-schema.json')
    for (const schemaPath of ['../../../samples/Billing/rpc-schema.json', '../../../samples/Billing/suite/time-tracking/web/rpc-schema.json']) {
      const text = readFileSync(new URL(schemaPath, import.meta.url), 'utf-8')
      expect(text).not.toContain('"const"')
      expect(text).not.toContain('"sortKeyFamilies"')
    }

    expect(billing.generated.typesSource).toBe(billing.committed('rpc-types.ts'))
    expect(billing.generated.schemasSource).toBe(billing.committed('rpc-schemas.ts'))
    expect(billing.generated.clientSource).toBe(billing.committed('rpc-client.ts'))
    expect(billing.generated.schemasSource).not.toContain('rpcSortKeyFamilies')
    await expect(timeTracking.generated.typesSource).toMatchFileSnapshot('__snapshots__/time-tracking/rpc-types.ts')
    await expect(timeTracking.generated.schemasSource).toMatchFileSnapshot('__snapshots__/time-tracking/rpc-schemas.ts')
    await expect(timeTracking.generated.clientSource).toMatchFileSnapshot('__snapshots__/time-tracking/rpc-client.ts')
  })
})

describe('answers of a newer server (spec 0162)', () => {
  const found = {properties: {name: {type: 'string'}, stock: {type: 'integer'}}, required: ['name', 'stock']}
  const missing = {properties: {reason: {type: 'integer'}}, required: ['reason']}
  // Told apart by a value and by a member further in, and one case whose members another one has all.
  const settled = {
    properties: {state: {enum: ['Settled']}, detail: {type: 'object', properties: {at: {type: 'string'}}, required: ['at']}},
    required: ['state', 'detail'],
  }
  const failed = {
    properties: {
      state: {enum: ['Failed', 'Rejected']},
      detail: {type: 'object', properties: {at: {type: 'string'}, why: {type: 'string'}}, required: ['at', 'why']},
    },
    required: ['state', 'detail'],
  }
  const named = {properties: {name: {type: 'string'}}, required: ['name']}
  const payment = {
    type: 'object',
    required: ['kind'],
    anyOf: [
      {properties: {kind: {const: 'paid'}, at: {type: 'string', format: 'date-time'}}, required: ['kind', 'at']},
      {properties: {kind: {const: 'sent'}}, required: ['kind']},
    ],
  }
  const invoice: JsonSchema = {
    type: 'object',
    properties: {
      id: {type: 'integer', minimum: 1},
      title: {type: 'string', minLength: 1, maxLength: 5, pattern: '^[A-Z]'},
      site: {type: 'string', format: 'uri'},
      status: {enum: ['Draft', 'Paid']},
      priority: {type: 'integer', enum: [1, 2]},
      previous: {enum: ['Draft', 'Paid', null]},
      tags: {type: 'array', items: {type: 'string', maxLength: 3}, maxItems: 1},
      payment,
      lookup: {type: 'object', anyOf: [found, missing]} as unknown as JsonSchema,
      outcome: {type: 'object', anyOf: [settled, failed]} as unknown as JsonSchema,
      item: {type: 'object', anyOf: [named, found]} as unknown as JsonSchema,
      totals: {type: 'object', additionalProperties: {type: 'integer'}},
      extra: {},
    },
    required: ['id', 'title', 'site', 'status', 'priority', 'tags', 'payment', 'lookup', 'outcome', 'item', 'totals', 'extra'],
  }
  const schema: RpcSchema = {
    methods: {
      'invoices.list': {
        params: {type: 'object', properties: {status: {enum: ['Draft', 'Paid']}, title: {type: 'string', maxLength: 5}}, required: ['status']},
        result: {type: 'object', properties: {items: {type: 'array', items: invoice}}, required: ['items']},
        readOnly: true,
      },
      'invoices.issue': {
        params: {type: 'object', properties: {}},
        result: invoice,
        errors: {'invoices.locked': {kind: 'conflict', data: {type: 'object', properties: {by: {enum: ['User', 'System']}}, required: ['by']}}},
      },
    },
    events: {'invoices.changed': {payload: {type: 'object', properties: {status: {enum: ['Draft', 'Paid']}}, required: ['status']}}},
  }
  const valid = {
    id: 7, title: 'Rent', site: 'https://example.org', status: 'Draft', priority: 1, tags: ['a'], payment: {kind: 'sent'},
    lookup: {name: 'x', stock: 1}, outcome: {state: 'Settled', detail: {at: 'noon'}}, item: {name: 'x'}, totals: {a: 1}, extra: null,
  }

  // What the answer of a newer server may look like, and what is broken whoever sent it.
  const passes: [string, Record<string, unknown>][] = [
    ['as the client knows it', {}],
    ['an enum value it does not know', {status: 'Overdue'}],
    ['a number of an enum it does not know', {priority: 3}],
    ['a nullable enum with a value it does not know', {previous: 'Overdue'}],
    ['a kind it does not know', {payment: {kind: 'refunded', amount: 3}}],
    ['a member it does not know in a known kind', {payment: {kind: 'paid', at: '2026-12-28', by: 'card'}}],
    ['a member it does not know in a case without a discriminator', {lookup: {name: 'x', stock: 1, place: 'B4'}}],
    ['a member it does not know', {currency: 'EUR'}],
    ['a text that is longer than it knows and breaks its pattern', {title: 'a longer title'}],
    ['a text in another format', {site: 'example.org'}],
    ['a number out of its range, and no whole one', {id: 0.5}],
    ['a list longer than it knows, with a longer text', {tags: ['longer', 'b']}],
    ['a value it does not know in a case without a discriminator', {outcome: {state: 'Lost', detail: {at: 'noon', why: 'late'}}}],
    ['a dictionary of more entries, and of none', {totals: {a: 1, b: 2}, extra: {any: [1]}}],
  ]
  const fails: [string, Record<string, unknown>][] = [
    ['a missing member', {title: undefined}],
    ['a missing enum', {status: undefined}],
    ['a member of another type', {id: '7'}],
    ['an enum of another type', {status: 3}],
    ['a number enum of another type', {priority: 'High'}],
    ['a known kind without a member', {payment: {kind: 'paid'}}],
    ['a kind of another type', {payment: {kind: 5}}],
    ['no kind', {payment: {}}],
    ['no case of a union without a discriminator', {lookup: {place: 'B4'}}],
    ['a member of another type in a case whose other members are a case of their own', {item: {name: 'x', stock: '7'}}],
    ['a dictionary that is none', {totals: 'x'}],
    ['a dictionary with a value of another type', {totals: {a: 'x'}}],
    ['a missing dictionary', {totals: undefined}],
    ['a missing member of any type', {extra: undefined}],
  ]

  for (const zod of ['zod', 'zod/v3']) {
    it(`FR-001 to FR-003, FR-007: passes what only a newer server sends and refuses a broken answer, with ${zod}`, async () => {
      const schemas = await importGeneratedSchemas(generateRpcClientFiles(schema).schemasSource, zod)
      const list = schemas.rpcResultSchemas['invoices.list']

      for (const [what, change] of passes) {
        expect(list.safeParse({items: [valid, {...valid, ...change}]}).success, what).toBe(true)
      }
      for (const [what, change] of fails) {
        expect(list.safeParse({items: [valid, {...valid, ...change}]}).success, what).toBe(false)
      }
      const parsed = list.safeParse({items: [{...valid, status: 'Overdue', payment: {kind: 'refunded', amount: 3}, lookup: {name: 'x', stock: 1, place: 'B4'}}]})
      expect(parsed.data).toMatchObject({items: [{status: 'Overdue', payment: {kind: 'refunded', amount: 3}, lookup: {name: 'x', stock: 1, place: 'B4'}}]})
      // The values tell the cases apart as well, so nothing a case knows is taken for something new and left out.
      const outcome = {state: 'Failed', detail: {at: 'noon', why: 'late'}}
      expect(list.safeParse({items: [{...valid, outcome}]}).data).toMatchObject({items: [{outcome}]})
      expect(schemas.rpcEventPayloadSchemas['invoices.changed'].safeParse({status: 'Overdue'}).success).toBe(true)
      expect(schemas.rpcErrorDataSchemas['invoices.issue']['invoices.locked'].safeParse({by: 'Robot'}).success).toBe(true)
    })

    it(`FR-004: refuses params with a value it does not know or that break a limit, with ${zod}`, async () => {
      const {rpcParamsSchemas} = await importGeneratedSchemas(generateRpcClientFiles(schema).schemasSource, zod)
      const params = rpcParamsSchemas['invoices.list']

      expect(params.safeParse({status: 'Draft', title: 'Rent'}).success).toBe(true)
      expect(params.safeParse({status: 'Overdue'}).success).toBe(false)
      expect(params.safeParse({status: 'Draft', title: 'a longer title'}).success).toBe(false)
    })
  }

  it('FR-005: names the known values only, so a complete switch and a complete table compile without a branch for others', () => {
    const usage = [
      "import type { RpcMethods } from './rpc-types.js'",
      "import { rpcResultSchemas } from './rpc-schemas.js'",
      "import type { z } from 'zod'",
      "type Invoice = RpcMethods['invoices.list']['result']['items'][number]",
      "const labels: Record<Invoice['status'], string> = { Draft: 'Draft', Paid: 'Paid' }",
      "export const label = (invoice: Invoice): string => labels[invoice.status] ?? invoice.status",
      'export function kind(payment: Invoice[\'payment\']): string {',
      '  switch (payment.kind) {',
      "    case 'paid': return payment.at",
      "    case 'sent': return 'sent'",
      // As the published page shows it: the compiler goes on checking the known kinds, a newer one has something to show.
      '    default: return otherKind(payment)',
      '  }',
      '}',
      'const otherKind = (payment: never): string => String((payment as { kind: unknown }).kind)',
      "export type Parsed = z.infer<typeof rpcResultSchemas['invoices.list']>['items'][number]",
      "export const parsed = (invoice: Parsed): string => labels[invoice.status]",
      "export const parsedKind: (payment: Parsed['payment']) => string = kind",
    ].join('\n')

    expect(typeCheck({...generatedSources(schema), ...tanstackStartStub(), 'usage.ts': usage},
      {exactOptionalPropertyTypes: true, noUncheckedIndexedAccess: true})).toEqual([])
  }, 120_000)

  it('FR-006: throws RpcResultValidationError with the operation, what is wrong and the Zod error as its cause', async () => {
    const client = await importGeneratedClient(generateRpcClientFiles(schema))
    const answering = (result: unknown) => client.createRpcClient({fetch: async () => jsonResponse(result)})

    const query = await answering({items: [{...valid, title: undefined}]}).call('invoices.list', {status: 'Draft'}).catch((error: unknown) => error)
    expect(query).toBeInstanceOf(client.RpcResultValidationError)
    expect(query).toMatchObject({name: 'RpcResultValidationError', method: 'invoices.list', readOnly: true})
    expect((query as Error).message).toContain('The answer of "invoices.list" does not have the shape this client expects: items[0].title: ')
    expect((query as { cause?: { issues?: unknown[] } }).cause?.issues).toHaveLength(1)
    expect(client.isRetryable(query)).toBe(false)

    // Inside a union the member is named as well, and not only the union.
    const inUnion = await answering({...valid, payment: {kind: 'paid'}, lookup: {name: 'x'}, item: {name: 'x', stock: '7'}})
      .call('invoices.issue', {}).catch((error: unknown) => error)
    expect(Object.keys((inUnion as { fieldErrors: object }).fieldErrors)).toEqual(['payment.at', 'lookup.stock', 'item.stock'])

    const command = await answering({}).call('invoices.issue', {}).catch((error: unknown) => error)
    expect(command).toMatchObject({name: 'RpcResultValidationError', method: 'invoices.issue', readOnly: false})
    await expect(answering({items: [{...valid, status: 'Overdue'}]}).call('invoices.list', {status: 'Draft'}))
      .resolves.toMatchObject({items: [{status: 'Overdue'}]})
  })
})

interface ZodLikeSchema {
  safeParse(value: unknown): { success: boolean; data?: unknown }
}

interface GeneratedSchemas {
  rpcParamsSchemas: Record<string, ZodLikeSchema>
  rpcResultSchemas: Record<string, ZodLikeSchema>
  rpcEventPayloadSchemas: Record<string, ZodLikeSchema>
  rpcErrorDataSchemas: Record<string, Record<string, ZodLikeSchema>>
}

// Writes the transpiled client beside its schemas and the package's own zod, so an answer goes through the real schemas.
async function importGeneratedClient(generated: { clientSource: string; schemasSource: string }): Promise<GeneratedClientModule & {
  RpcResultValidationError: new (...args: never[]) => Error
}> {
  const dir = writeGeneratedSchemas(generated.schemasSource, 'zod')
  writeFileSync(join(dir, 'rpc-client.js'), ts.transpileModule(generated.clientSource, {
    compilerOptions: {module: ts.ModuleKind.ES2022, target: ts.ScriptTarget.ES2022},
  }).outputText, 'utf-8')
  return await import(pathToFileURL(join(dir, 'rpc-client.js')).href)
}

// Transpiles a generated rpc-schemas.ts and imports it with the package's own zod, so its schemas parse for real. Its
// `import type` lines are erased; zod is found the way typeCheck finds it, hoisted by the npm workspace.
// `zod` names the entry they import: zod/v3 is the older of the two versions the client supports.
async function importGeneratedSchemas(source: string, zod = 'zod'): Promise<GeneratedSchemas> {
  return await import(pathToFileURL(join(writeGeneratedSchemas(source, zod), 'rpc-schemas.js')).href) as GeneratedSchemas
}

function writeGeneratedSchemas(source: string, zod: string): string {
  const dir = mkdtempSync(join(tmpdir(), 'elarion-rpc-zod-'))
  mkdirSync(join(dir, 'node_modules'), {recursive: true})
  symlinkSync(dirname(createRequire(import.meta.url).resolve('zod/package.json')), join(dir, 'node_modules', 'zod'), 'dir')
  writeFileSync(join(dir, 'package.json'), JSON.stringify({type: 'module'}), 'utf-8')
  writeFileSync(join(dir, 'rpc-schemas.js'), ts.transpileModule(source.replace("from 'zod'", `from '${zod}'`), {
    compilerOptions: {module: ts.ModuleKind.ES2022, target: ts.ScriptTarget.ES2022},
  }).outputText, 'utf-8')
  return dir
}
