import {describe, expect, it} from 'vitest'
import {mkdirSync, mkdtempSync, writeFileSync} from 'node:fs'
import {tmpdir} from 'node:os'
import {dirname, join} from 'node:path'
import {pathToFileURL} from 'node:url'
import ts from 'typescript'
import {generateRpcClientFiles, type RpcSchema} from '../src/generate.js'
import {typeCheck} from './type-check.js'

// Spec 0119, the client hook of a module's UI package. The headless package and React are stand-ins here; the Jobs
// package and the Billing sample build the generated hook against the real ones.
describe('--framework elarion-ui', () => {
  it('writes the hook of the module, with the blocks the schema has', () => {
    const generated = generateRpcClientFiles(richSchema(), {framework: 'elarion-ui', sourceLabel: 'notes.json'})

    expect(generated.frameworkAdapterFileName).toBe('module-client.ts')
    const source = generated.frameworkAdapterSource as string
    expect(source).toContain('// Source: notes.json\n// Module: Notes\n')
    expect(source).toContain('export function useNotesClient(): NotesClient {')
    expect(source).toContain('export function createNotesClient(transport: ShellTransport): NotesClient {')
    for (const block of ['limits: rpcLimits,', 'sortKeys: rpcSortKeys,', 'maxSortLevels: rpcMaxSortLevels,',
      'presets: rpcPresets,', 'decisionQuestion,']) {
      expect(source).toContain(`    ${block}`)
    }
    expect(typeCheck({...packageStubs(), ...files(generated)})).toEqual([])
  })

  it('binds nothing the schema does not have', () => {
    const generated = generateRpcClientFiles(plainSchema('Notes'), {framework: 'elarion-ui'})

    expect(generated.frameworkAdapterSource).not.toMatch(/rpcLimits|rpcSortKeys|rpcMaxSortLevels|rpcPresets|decisionQuestion/)
    expect(typeCheck({...packageStubs(), ...files(generated)})).toEqual([])
  })

  it('changes no other file, and writes none without the option', () => {
    const without = generateRpcClientFiles(richSchema())
    const {frameworkAdapterFileName, frameworkAdapterSource, ...core} =
      generateRpcClientFiles(richSchema(), {framework: 'elarion-ui'})

    expect(without.frameworkAdapterSource).toBeUndefined()
    expect(without).toEqual({...core, frameworkAdapterFileName: undefined, frameworkAdapterSource: undefined})
    expect([frameworkAdapterFileName, frameworkAdapterSource]).not.toContain(undefined)
  })

  it('binds the module\'s HTTP endpoints too, where it has any', async () => {
    const schema = plainSchema('Notes')
    const withEndpoint: RpcSchema = {
      ...schema,
      endpoints: {'notes.export': {verb: 'GET', route: '/notes/export', module: 'Notes', params: {type: 'object'}, file: true, readOnly: true}},
    }
    const generated = generateRpcClientFiles(withEndpoint, {framework: 'elarion-ui'})

    const source = generated.frameworkAdapterSource as string
    expect(source).toContain('export function createNotesHttpClient(transport: ShellTransport): HttpClient {')
    expect(source).toContain('export function useNotesHttpClient(): HttpClient {')
    expect(source).toContain('baseUrl: httpBaseUrl(transport)')
    expect(typeCheck({...packageStubs(), ...files(generated), 'http-client.ts': generated.httpClientSource as string})).toEqual([])
    expect(generateRpcClientFiles(withEndpoint, {framework: 'elarion-ui', importExtension: 'ts'}).frameworkAdapterSource)
      .toContain("from './http-client.ts'")
    expect(generateRpcClientFiles(schema, {framework: 'elarion-ui'}).frameworkAdapterSource).not.toMatch(/HttpClient|httpBaseUrl/)
  })

  it('refuses a schema that names no module', () => {
    const {module: _, ...host} = plainSchema('Notes')
    expect(() => generateRpcClientFiles(host, {framework: 'elarion-ui'})).toThrow(/this schema names no module/)
  })

  it.each([['time-tracking', 'useTimeTrackingClient', 'TimeTrackingClient'], ['Billing.Core', 'useBillingCoreClient', 'BillingCoreClient'],
    ['2fa', 'use2faClient', '_2faClient']])('names the hook of module %s %s', (module, hook, type) => {
    const generated = generateRpcClientFiles(plainSchema(module), {framework: 'elarion-ui'})
    expect(generated.frameworkAdapterSource).toContain(`export function ${hook}(): ${type} {`)
    expect(typeCheck({...packageStubs(), ...files(generated)})).toEqual([])
  })

  it('takes the file name and the import extension it is given', () => {
    const generated = generateRpcClientFiles(plainSchema('Notes'),
      {framework: 'elarion-ui', frameworkAdapterFileName: 'hook.ts', importExtension: 'ts'})
    expect(generated.frameworkAdapterFileName).toBe('hook.ts')
    expect(generated.frameworkAdapterSource).toContain("from './rpc-client.ts'")
  })

  it('answers the same client while the transport is the same, and calls over it', async () => {
    const dir = mkdtempSync(join(tmpdir(), 'elarion-module-client-'))
    const all = {...packageStubs(), ...files(generateRpcClientFiles(plainSchema('Notes'), {framework: 'elarion-ui'}))}
    // The schemas need zod, which this test does not.
    all['rpc-schemas.ts'] = [
      "const schemas = {'notes.list': {parse: (value: unknown) => value}}",
      'export const rpcParamsSchemas = schemas, rpcResultSchemas = schemas, rpcErrorDataSchemas = {}',
    ].join('\n')
    for (const [name, source] of Object.entries({'package.json': '{"type":"module"}', ...all})) {
      const target = join(dir, name.endsWith('.d.ts') ? name : name.replace(/\.ts$/, '.js'))
      mkdirSync(dirname(target), {recursive: true})
      writeFileSync(target, name.endsWith('.ts') && !name.endsWith('.d.ts')
        ? ts.transpileModule(source, {compilerOptions: {module: ts.ModuleKind.ES2022, target: ts.ScriptTarget.ES2022}}).outputText
        : source, 'utf-8')
    }
    interface Client { call(method: string, params: unknown): Promise<unknown> }
    const {useNotesClient, createNotesClient} = await import(pathToFileURL(join(dir, 'module-client.js')).href) as
      {useNotesClient(): Client; createNotesClient(transport: unknown): Client}
    const shell = await import(pathToFileURL(join(dir, 'node_modules/@swimmesberger/elarion-ui-headless/react.js')).href) as
      {setTransport(transport: unknown): void}
    const urls: string[] = []
    const transport = (rpcUrl: string) => ({
      rpcUrl,
      fetch: async (input: RequestInfo | URL) => {
        urls.push(String(input instanceof Request ? input.url : input))
        return new Response('{}', {headers: {'content-type': 'application/json'}})
      },
    })

    shell.setTransport(transport('https://one.test/rpc'))
    const first = useNotesClient()
    expect(useNotesClient()).toBe(first)
    await first.call('notes.list', {})
    shell.setTransport(transport('https://two.test/rpc'))
    expect(useNotesClient()).not.toBe(first)
    expect(urls).toHaveLength(1)
    expect(urls[0]).toMatch(/^https:\/\/one\.test\/rpc/)

    // Without a component: a search provider gets the transport as a value.
    await createNotesClient(transport('https://three.test/rpc')).call('notes.list', {})
    expect(urls[1]).toMatch(/^https:\/\/three\.test\/rpc/)
  })
})

function files(generated: ReturnType<typeof generateRpcClientFiles>): Record<string, string> {
  return {
    [generated.typesFileName]: generated.typesSource,
    [generated.schemasFileName]: generated.schemasSource,
    [generated.clientFileName]: generated.clientSource,
    [generated.frameworkAdapterFileName as string]: generated.frameworkAdapterSource as string,
  }
}

function plainSchema(module: string): RpcSchema {
  return {
    prefix: '/rpc',
    module,
    methods: {'notes.list': {module, params: {type: 'object'}, result: {type: 'object'}, readOnly: true}},
  }
}

function packageStubs(): Record<string, string> {
  const headless = 'node_modules/@swimmesberger/elarion-ui-headless'
  return {
    'node_modules/react/package.json': JSON.stringify({name: 'react', type: 'module', exports: {'.': {types: './index.d.ts', default: './index.js'}}}),
    'node_modules/react/index.d.ts': 'export declare function useMemo<T>(factory: () => T, deps: readonly unknown[]): T\n',
    'node_modules/react/index.js': [
      'let last',
      'export function useMemo(factory, deps) {',
      '  if (!last || last.deps.some((dep, i) => dep !== deps[i])) last = {deps, value: factory()}',
      '  return last.value',
      '}',
    ].join('\n'),
    [`${headless}/package.json`]: JSON.stringify({
      name: '@swimmesberger/elarion-ui-headless',
      type: 'module',
      exports: {'.': {types: './index.d.ts', default: './index.js'}, './react': {types: './react.d.ts', default: './react.js'}},
    }),
    [`${headless}/index.d.ts`]: [
      'export interface ElarionClient<M> { call: unknown; readonly methods?: M }',
      'export declare function defineElarionClient<M>(binding: {',
      '  call: unknown; methodInfo: object; paramsSchemas?: object; invalidatedBy?: unknown; sortKeys?: object',
      '  maxSortLevels?: object; limits?: object; presets?: object; decisionQuestion?: unknown',
      '}): ElarionClient<M>',
      'export declare function httpBaseUrl(transport: { readonly rpcUrl: string; readonly httpUrl?: string }): string',
      '',
    ].join('\n'),
    [`${headless}/index.js`]: 'export const defineElarionClient = (binding) => ({...binding})\n',
    [`${headless}/react.d.ts`]: [
      'export interface ShellTransport {',
      '  rpcUrl: string; headers?: HeadersInit; fetch?: (input: RequestInfo | URL, init?: RequestInit) => Promise<Response>',
      '}',
      'export declare function useShell(): { transport: ShellTransport }',
      '',
    ].join('\n'),
    [`${headless}/react.js`]: 'let transport\nexport const setTransport = (next) => { transport = next }\nexport const useShell = () => ({transport})\n',
  }
}

/** A module with one entry for each optional block: a limit, sort keys with a level cap, a preset and a decision. */
function richSchema(): RpcSchema {
  const schema = plainSchema('Notes')
  schema.methods['notes.list'] = {
    ...schema.methods['notes.list'],
    params: {type: 'object', properties: {q: {type: 'string', maxLength: 200}}},
    presets: {all: {}},
    sortKeys: [{key: 'title', direction: 'asc', default: true}],
    maxSortLevels: 2,
  }
  schema.methods['notes.remove'] = {
    module: 'Notes',
    params: {
      type: 'object',
      properties: {
        decisions: {
          type: ['array', 'null'],
          items: {
            type: 'object',
            properties: {code: {type: 'string', enum: ['notes.shared']}, option: {type: 'string', enum: ['confirm']}},
            required: ['code'],
          },
        },
      },
    },
    result: {type: 'object'},
    errors: {'notes.shared': {kind: 'decision_required', decision: {options: ['confirm']}}},
  }
  return schema
}
