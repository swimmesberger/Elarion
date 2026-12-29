import {mkdirSync, mkdtempSync, symlinkSync, writeFileSync} from 'node:fs'
import {createRequire} from 'node:module'
import {tmpdir} from 'node:os'
import {dirname, join} from 'node:path'
import {pathToFileURL} from 'node:url'
import ts from 'typescript'
import {describe, expect, it, vi} from 'vitest'
import {generateRpcClientFiles, type JsonSchema, type RpcSchema} from '../src/generate.js'
import {typeCheck} from './type-check.js'

// The client of the [HttpEndpoint] handlers that are not operations (spec 0065, ADR-0219).

type Fetch = (url: string, init: RequestInit) => Promise<Response>
type Call = (params: unknown, options?: Record<string, unknown>) => Promise<unknown>

interface HttpModule {
  createHttpApi(options?: Record<string, unknown>): {
    banking: Record<string, Call>
    $client: { fetch(endpoint: string, params: unknown): Promise<Response> }
  }

  httpEndpointUrl(endpoint: string, params: unknown, options?: Record<string, unknown>): string

  isHttpEndpointError(endpoint: string, error: unknown): boolean

  httpLimits: Record<string, unknown>
  httpEndpointInfo: Record<string, unknown>
}

const STATEMENTS = 'banking.exportStatements'
const PDF = {ids: ['a'], format: 'Pdf'}

describe('HTTP endpoint client (ADR-0219)', () => {
  it('spec 0065, FR-006: a schema without endpoints emits no HTTP client and the same files as before', () => {
    const {endpoints: _, ...schema} = httpSchema()
    const without = generateRpcClientFiles(schema)

    expect(without.httpClientSource).toBeUndefined()
    expect(without.httpClientFileName).toBeUndefined()
    expect(without.clientSource).not.toContain('rpcInternals')
  })

  it('keeps endpoints out of the RPC client: no method name, no params schema', () => {
    const generated = generateRpcClientFiles(httpSchema())

    expect(generated.httpClientFileName).toBe('http-client.ts')
    for (const source of [generated.typesSource, generated.schemasSource, generated.clientSource]) {
      expect(source).not.toContain(STATEMENTS)
    }
  })

  it('spec 0150, FR-011: a query asks for a current answer after a command, whichever client sent it', async () => {
    const key = Symbol.for('elarion.currentAnswersUntil')
    const page = globalThis as unknown as Record<symbol, unknown>
    delete page[key]
    const http = await load(httpSchema())
    const sent: (RequestCache | undefined)[] = []
    const api = http.createHttpApi({
      fetch: async (_url: string, init: RequestInit) => {
        sent.push(init.cache)
        return json(init.method === 'GET' ? {statements: []} : {id: 'r-1'})
      },
      validateResults: false,
      validateParams: false,
    }).banking

    await api.findStatements({})
    await api.attach({id: '7', payload: {}})
    await api.findStatements({})
    delete page[key]

    expect(sent).toEqual([undefined, undefined, 'no-cache'])
  })

  it('type-checks under NodeNext, with the stricter flags and with no operation at all', () => {
    const stricter = {exactOptionalPropertyTypes: true, noUncheckedIndexedAccess: true, noUnusedLocals: true}

    expect(typeCheck(sources(httpSchema()), stricter)).toEqual([])
    const {methods: _, ...endpointsOnly} = httpSchema()
    expect(typeCheck(sources({...endpointsOnly, methods: {}, module: 'Banking'}))).toEqual([])
    const plain = httpSchema()
    plain.endpoints = {[STATEMENTS]: plain.endpoints![STATEMENTS]}
    expect(typeCheck(sources(plain), stricter)).toEqual([])
  }, 120_000)

  it('spec 0065, P1 1: types the request, its enum and the file answer, so a wrong call does not compile', () => {
    const files = {
      ...sources(httpSchema()),
      'usage.ts': [
        "import { createHttpApi, httpEndpointUrl, httpLimits, isHttpEndpointError, type HttpParams } from './http-client.js'",
        'const http = createHttpApi({ headers: () => ({ Authorization: "x" }) })',
        "const params: HttpParams<'banking.exportStatements'> = { ids: ['a'], format: 'Pdf' }",
        'const file: File = await http.banking.exportStatements(params)',
        'const limit: 1000 = httpLimits["banking.exportStatements"].ids.maxItems',
        'await http.banking.importStatement({ file, accountId: 1 })',
        'await http.banking.deleteStatement({ id: "1" })',
        "const url: string = httpEndpointUrl('banking.findStatements', { year: 2026 })",
        '// @ts-expect-error an unknown format',
        "await http.banking.exportStatements({ ids: ['a'], format: 'Doc' })",
        '// @ts-expect-error an unknown endpoint',
        "httpEndpointUrl('banking.nope', {})",
        'try { await http.banking.exportStatements(params) } catch (error) {',
        "  if (isHttpEndpointError('banking.exportStatements', error)) { const missing: string[] = error.data.ids; void missing }",
        '}',
        'void limit; void url',
      ].join('\n'),
    }

    expect(typeCheck(files)).toEqual([])
  }, 60_000)

  it('spec 0065, P1 1: posts the JSON body to the mapped route and answers the named file', async () => {
    const http = await load()
    const fetch = vi.fn<Fetch>(async () => new Response('%PDF', {
      headers: {
        'Content-Type': 'application/pdf',
        'Content-Disposition': 'attachment; filename=Auszug.pdf; filename*=UTF-8\'\'Ausz%C3%BCge.pdf',
      },
    }))

    const file = await http.createHttpApi({fetch, baseUrl: 'https://erp.test/app/'}).banking.exportStatements(PDF) as File

    const [url, init] = fetch.mock.calls[0]
    expect(url).toBe('https://erp.test/app/api/banking/statements/export')
    expect(init.method).toBe('POST')
    expect(new Headers(init.headers).get('Content-Type')).toBe('application/json')
    expect(JSON.parse(String(init.body))).toEqual(PDF)
    expect(file).toBeInstanceOf(File)
    expect([file.name, file.type, await file.text()]).toEqual(['Auszüge.pdf', 'application/pdf', '%PDF'])
  })

  it('spec 0162, FR-006: throws RpcResultValidationError for an answer without a known member, and passes one with a new member', async () => {
    const http = await load()
    const api = (answer: unknown) => http.createHttpApi({fetch: async () => json(answer)}).banking

    await expect(api([{id: 'a', currency: 'EUR'}]).findStatements({})).resolves.toEqual([{id: 'a'}])
    await expect(api([{id: 'a'}, {currency: 'EUR'}]).findStatements({})).rejects.toMatchObject({
      name: 'RpcResultValidationError', method: 'banking.findStatements', readOnly: true, cause: {issues: [{path: [1, 'id']}]},
    })
    await expect(api({}).importStatement({file: new File(['x'], 'x.pdf'), accountId: 1})).rejects.toMatchObject({
      name: 'RpcResultValidationError', readOnly: false,
    })
  })

  it('spec 0065, P1 2: refuses params over a declared limit before sending, keyed like a server validation error', async () => {
    const http = await load()
    const fetch = vi.fn<Fetch>()
    const tooMany = {ids: Array.from({length: 1001}, () => 'a'), format: 'Pdf'}

    await expect(http.createHttpApi({fetch}).banking.exportStatements(tooMany))
      .rejects.toMatchObject({name: 'RpcParamsValidationError', method: STATEMENTS, fieldErrors: {ids: expect.anything()}})
    expect(fetch).not.toHaveBeenCalled()
    expect(http.httpLimits).toMatchObject({[STATEMENTS]: {ids: {maxItems: 1000}}})
  })

  it('throws the RpcError of a problem answer with its declared kind and data, and a transport error for a page', async () => {
    const http = await load()
    const api = (response: Response) => http.createHttpApi({fetch: async () => response}).banking

    const error = await api(problem(404, {code: 'statements.missing', detail: 'Gone', data: {ids: ['a']}}))
      .exportStatements(PDF).catch((e: unknown) => e)
    expect(error).toMatchObject({name: 'RpcError', status: 404, code: 'statements.missing', kind: 'not_found', declared: true, data: {ids: ['a']}})
    expect(http.isHttpEndpointError(STATEMENTS, error)).toBe(true)

    await expect(api(problem(404, {code: 'statements.missing', data: {ids: 1}})).exportStatements(PDF))
      .rejects.toMatchObject({name: 'RpcProtocolError'})
    await expect(api(problem(403, {code: 'forbidden'})).exportStatements(PDF)).rejects.toMatchObject({declared: false, kind: 'forbidden'})
    await expect(api(new Response('<html>', {status: 502})).exportStatements(PDF)).rejects.toMatchObject({name: 'RpcTransportError', status: 502})
  })

  it('spec 0065, P2 1: sends each member where the server reads it: route, query, header', async () => {
    const http = await load()
    const fetch = vi.fn<Fetch>(async () => json([{id: '1'}]))

    const found = await http.createHttpApi({fetch, baseUrl: 'https://erp.test'}).banking.findStatements(
      {year: 2026, kinds: ['Open', 'Closed'], search: null, tenant: 'a/b'}, {headers: {'X-Extra': '1'}})

    const [url, init] = fetch.mock.calls[0]
    expect(url).toBe('https://erp.test/api/banking/statements/2026?kinds=Open&kinds=Closed')
    expect(init.body).toBeNull()
    expect(new Headers(init.headers).get('X-Tenant')).toBe('a/b')
    expect(new Headers(init.headers).get('X-Extra')).toBe('1')
    expect(new Headers(init.headers).get('Content-Type')).toBeNull()
    expect(found).toEqual([{id: '1'}])
  })

  it('builds a URL for a link, leaves out an optional route parameter and asks for one no member carries', async () => {
    const http = await load()

    expect(http.httpEndpointUrl('banking.findStatements', {})).toBe('/api/banking/statements')
    expect(http.httpEndpointUrl('banking.findStatements', {year: 2026, search: 'a&b'})).toBe('/api/banking/statements/2026?q=a%26b')
    expect(() => http.httpEndpointUrl('banking.readDocument', {path: 'x'})).toThrow(/"tenant"/)
    expect(http.httpEndpointUrl('banking.readDocument', {path: 'a b/c.pdf'}, {routeValues: {tenant: 't 1'}}))
      .toBe('/t%201/documents/a%20b/c.pdf')
  })

  it('spec 0065, P2 2: sends a form file as multipart with its fields, and an idempotency key', async () => {
    const http = await load()
    const fetch = vi.fn<Fetch>(async () => json({imported: 2}))
    const file = new File(['x'], 'camt.xml', {type: 'application/xml'})

    const result = await http.createHttpApi({fetch, idempotency: {generateKey: () => 'key-1'}}).banking
      .importStatement({file, accountId: 7})

    const form = fetch.mock.calls[0][1].body as FormData
    expect((form.get('file') as File).name).toBe('camt.xml')
    expect(form.get('AccountId')).toBe('7')
    const headers = new Headers(fetch.mock.calls[0][1].headers)
    expect(headers.get('Content-Type')).toBeNull()
    expect(headers.get('Idempotency-Key')).toBe('key-1')
    expect(result).toEqual({imported: 2})
  })

  it('sends one body member as the JSON body, with a file inside it as the base64 envelope', async () => {
    const http = await load()
    const fetch = vi.fn<Fetch>(async () => new Response(null, {status: 204}))

    const result = await http.createHttpApi({fetch}).banking.attach(
      {id: '5', payload: {scan: new File(['hi'], 'a.txt', {type: 'text/plain'})}})

    const [url, init] = fetch.mock.calls[0]
    expect(url).toBe('/api/banking/statements/5/scan')
    expect(init.method).toBe('PUT')
    expect(JSON.parse(String(init.body))).toEqual({scan: {contentType: 'text/plain', fileName: 'a.txt', data: 'aGk='}})
    expect(result).toBeUndefined()
  })

  it('aborts at the handler\'s timeout tag, maps errors, and hands out the unread response with fetch', async () => {
    const http = await load()
    const hanging: Fetch = (_, init) => new Promise((_resolve, reject) => {
      init.signal?.addEventListener('abort', () => reject(new DOMException('aborted', 'AbortError')))
    })
    const seen: unknown[] = []
    const api = http.createHttpApi({
      fetch: hanging,
      mapError: (error: unknown, context: unknown) => {
        seen.push(context)
        return new Error('mapped', {cause: error})
      },
    })
    await expect(api.banking.deleteStatement({id: '1'})).rejects.toMatchObject({message: 'mapped', cause: {name: 'RpcTimeoutError', timeoutMs: 5}})
    expect(seen).toEqual([{methods: [], endpoint: 'banking.deleteStatement'}])

    const raw = http.createHttpApi({fetch: async () => new Response('bytes')})
    expect(await (await raw.$client.fetch(STATEMENTS, PDF)).text()).toBe('bytes')
  })

  it('states what an endpoint requires, its verb and its route', async () => {
    const http = await load()

    expect(http.httpEndpointInfo[STATEMENTS]).toEqual({
      verb: 'POST',
      route: '/api/banking/statements/export',
      readOnly: false,
      idempotent: false,
      requires: {anonymous: false, authenticated: false, permissions: ['banking.exportStatements'], roles: [], serverChecks: false},
      tags: {},
    })
  })

  it('spec 0066, FR-006: says how large a request an endpoint or operation takes, only when one declares it', () => {
    const declared = httpSchema()
    declared.endpoints![STATEMENTS].maxRequestBytes = 1024
    declared.methods['banking.list'].maxRequestBytes = 2048
    const generated = generateRpcClientFiles(declared)

    expect(generated.httpClientSource).toContain('"maxRequestBytes":1024')
    expect(generated.clientSource).toContain('"maxRequestBytes":2048')
    expect(typeCheck({
      ...sources(declared),
      'usage.ts': [
        "import { httpEndpointInfo } from './http-client.js'",
        "import { rpcMethodInfo } from './rpc-client.js'",
        "export const limits: (number | undefined)[] = [httpEndpointInfo['banking.exportStatements'].maxRequestBytes, rpcMethodInfo['banking.list'].maxRequestBytes]",
      ].join('\n'),
    })).toEqual([])
    expect(generateRpcClientFiles(httpSchema()).clientSource).not.toContain('maxRequestBytes')
  }, 60_000)

  it('imports the .ts files with importExtension ts', () => {
    const generated = generateRpcClientFiles(httpSchema(), {importExtension: 'ts', httpClientFileName: 'http.ts'})

    expect(generated.httpClientFileName).toBe('http.ts')
    expect(generated.httpClientSource).toContain("from './rpc-client.ts'")
  })
})

function sources(schema: RpcSchema): Record<string, string> {
  const generated = generateRpcClientFiles(schema)
  return {
    [generated.typesFileName]: generated.typesSource,
    [generated.schemasFileName]: generated.schemasSource,
    [generated.clientFileName]: generated.clientSource,
    [generated.httpClientFileName!]: generated.httpClientSource!,
    ...(generated.vocabularyFileName !== undefined ? {[generated.vocabularyFileName]: generated.vocabularySource!} : {}),
  }
}

let loaded: Promise<HttpModule> | undefined

// The generated files as they run in an application: transpiled, beside the real zod.
function load(): Promise<HttpModule> {
  loaded ??= (async () => {
    const dir = mkdtempSync(join(tmpdir(), 'elarion-http-client-'))
    writeFileSync(join(dir, 'package.json'), JSON.stringify({type: 'module'}))
    mkdirSync(join(dir, 'node_modules'))
    symlinkSync(dirname(createRequire(import.meta.url).resolve('zod/package.json')), join(dir, 'node_modules', 'zod'), 'dir')
    for (const [name, source] of Object.entries(sources(httpSchema()))) {
      const {outputText} = ts.transpileModule(source, {
        compilerOptions: {module: ts.ModuleKind.ES2022, target: ts.ScriptTarget.ES2022},
      })
      writeFileSync(join(dir, name.replace(/\.ts$/, '.js')), outputText)
    }
    return await import(pathToFileURL(join(dir, 'http-client.js')).href) as HttpModule
  })()
  return loaded
}

function json(body: unknown): Response {
  return new Response(JSON.stringify(body), {headers: {'Content-Type': 'application/json'}})
}

function problem(status: number, body: Record<string, unknown>): Response {
  return new Response(JSON.stringify({status, ...body}), {status, headers: {'Content-Type': 'application/problem+json'}})
}

function httpSchema(): RpcSchema {
  const file: JsonSchema = {
    type: 'object',
    'x-elarion-file': true,
    properties: {contentType: {type: 'string'}, data: {type: 'string'}},
    required: ['contentType', 'data'],
  }
  return {
    methods: {'banking.list': {params: {type: 'object', properties: {}}, result: {type: 'integer'}}},
    endpoints: {
      [STATEMENTS]: {
        verb: 'POST',
        route: '/api/banking/statements/export',
        params: {
          type: 'object',
          properties: {
            ids: {type: 'array', items: {type: 'string'}, minItems: 1, maxItems: 1000},
            format: {enum: ['Pdf', 'Xlsx']},
            options: {type: ['object', 'null'], properties: {grouped: {type: 'boolean'}}},
          },
          required: ['ids', 'format'],
        },
        file: true,
        module: 'Banking',
        requires: {permissions: ['banking.exportStatements']},
        errors: {
          'statements.missing': {
            kind: 'not_found',
            data: {type: 'object', properties: {ids: {type: 'array', items: {type: 'string'}}}, required: ['ids']},
          },
        },
      },
      'banking.findStatements': {
        verb: 'GET',
        route: '/api/banking/statements/{year?}',
        params: {
          type: 'object',
          properties: {
            year: {type: ['integer', 'null']},
            kinds: {type: ['array', 'null'], items: {enum: ['Open', 'Closed']}},
            search: {type: ['string', 'null']},
            tenant: {type: ['string', 'null']},
          },
        },
        bindings: {
          year: {in: 'route', name: 'Year'},
          kinds: {in: 'query', name: 'kinds'},
          search: {in: 'query', name: 'q'},
          tenant: {in: 'header', name: 'X-Tenant'},
        },
        result: {type: 'array', items: {type: 'object', properties: {id: {type: 'string'}}, required: ['id']}},
        readOnly: true,
      },
      'banking.readDocument': {
        verb: 'GET',
        route: '/{tenant}/documents/{*path}',
        params: {type: 'object', properties: {path: {type: 'string'}}, required: ['path']},
        bindings: {path: {in: 'route', name: 'path'}},
        file: true,
        readOnly: true,
      },
      'banking.importStatement': {
        verb: 'POST',
        route: '/api/banking/statements',
        params: {type: 'object', properties: {file, accountId: {type: 'integer'}}, required: ['file', 'accountId']},
        bindings: {file: {in: 'form', name: 'file'}, accountId: {in: 'form', name: 'AccountId'}},
        result: {type: 'object', properties: {imported: {type: 'integer'}}, required: ['imported']},
        idempotent: true,
      },
      'banking.attach': {
        verb: 'PUT',
        route: '/api/banking/statements/{id}/scan',
        params: {
          type: 'object',
          properties: {
            id: {type: 'string'},
            payload: {type: 'object', properties: {scan: file, staged: {type: ['string', 'null'], 'x-elarion-upload': true}}, required: ['scan']},
          },
          required: ['id', 'payload'],
        },
        bindings: {id: {in: 'route', name: 'id'}, payload: {in: 'body', name: 'payload'}},
      },
      'banking.deleteStatement': {
        verb: 'DELETE',
        route: '/api/banking/statements/{id}',
        params: {type: 'object', properties: {id: {type: 'string'}}, required: ['id']},
        bindings: {id: {in: 'route', name: 'id'}},
        tags: {timeout: '5ms'},
      },
    },
  }
}
