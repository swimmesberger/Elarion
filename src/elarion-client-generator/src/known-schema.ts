import {UnsupportedJsonSchemaError} from './json-schema.js'
import type {JsonSchema, RpcSchema} from './schema.js'

// The members this generator knows of each object in rpc-schema.json, besides the JSON Schemas in it. A member the export
// gains is added here with the code that reads it, or with a word on why the client has no use for it.
// `packages`, `aliases`, `httpApi`, `keyRequired`, what an event requires, `x-elarion-reader-fills` and `x-elarion-enum-numbers`
// are for the build that compares the schema with the last release (ADR-0315): a call is the same with or without them, and
// goes to the present name.
const ROOT = ['$schema', 'title', 'prefix', 'module', 'packages', 'methods', 'endpoints', 'capabilities', 'events', 'constants']
const METHOD = [
  'params', 'result', 'errors', 'idempotent', 'keyRequired', 'maxRequestBytes', 'module', 'aliases', 'httpApi', 'requires', 'readOnly',
  'tags', 'resources', 'presets', 'sortKeys', 'maxSortLevels', 'sortKeyFamilies',
]
const ENDPOINT = [
  'verb', 'route', 'httpApi', 'params', 'bindings', 'result', 'file', 'module', 'aliases', 'idempotent', 'keyRequired',
  'maxRequestBytes', 'errors', 'requires', 'readOnly', 'tags',
]
const BINDING = ['in', 'name']
const ERROR = ['kind', 'data', 'decision']
const DECISION = ['options', 'perItem']
const REQUIREMENTS = [
  'anonymous', 'authenticated', 'permissions', 'anyOfPermissions', 'roles', 'memberPermissions', 'serverChecks',
]
const MEMBER_PERMISSION = ['member', 'permissions', 'anyOf']
const SORT_KEY = ['key', 'direction', 'default']
const SORT_KEY_FAMILY = ['prefix', 'direction']
const CAPABILITIES = ['modules', 'permissions', 'roles', 'permissionSets', 'sections']
const CAPABILITY_MODULE = ['features']
const CAPABILITY_PERMISSION = ['permission', 'resource', 'verb']
const PERMISSION_SET = ['id', 'module', 'name', 'label', 'description', 'permissions']
const EVENT = ['payload', 'module', 'requires']

const KEYWORD_PREFIX = 'x-elarion-'
const KEYWORDS: ReadonlySet<string> = new Set([
  'x-elarion-file', 'x-elarion-upload', 'x-elarion-max-bytes', 'x-elarion-content-types', 'x-elarion-file-extensions',
  'x-elarion-error-messages', 'x-elarion-visible-with', 'x-elarion-reader-fills', 'x-elarion-enum-numbers',
])

/**
 * Refuses a schema that says something this generator does not know (spec 0162, FR-018): a member of the document, or an
 * `x-elarion-` keyword in a JSON Schema. A client generated without it would silently do less than the server says. A plain
 * JSON Schema keyword the generator does not read is no such thing: the exporter's own keywords all carry the prefix.
 *
 * @throws UnsupportedJsonSchemaError naming the path of the part and the package to update.
 */
export function assertKnownSchema(schema: RpcSchema): void {
  known(schema, ROOT, '')
  for (const [name, method] of entries(schema.methods)) {
    const path = `methods.${name}`
    known(method, METHOD, path)
    call(method, path)
    each(method['sortKeys'], (key, index) => known(key, SORT_KEY, `${path}.sortKeys[${index}]`))
    each(method['sortKeyFamilies'], (family, index) => known(family, SORT_KEY_FAMILY, `${path}.sortKeyFamilies[${index}]`))
  }
  for (const [name, endpoint] of entries(schema.endpoints)) {
    const path = `endpoints.${name}`
    known(endpoint, ENDPOINT, path)
    call(endpoint, path)
    for (const [member, binding] of entries(endpoint['bindings'])) known(binding, BINDING, `${path}.bindings.${member}`)
  }
  for (const [topic, event] of entries(schema.events)) {
    known(event, EVENT, `events.${topic}`)
    keywords(event['payload'], `events.${topic}.payload`)
    requirements(event['requires'], `events.${topic}.requires`)
  }

  const capabilities = schema.capabilities as Node | undefined
  if (capabilities === undefined) return
  known(capabilities, CAPABILITIES, 'capabilities')
  for (const [name, module] of entries(capabilities['modules'])) known(module, CAPABILITY_MODULE, `capabilities.modules.${name}`)
  each(capabilities['permissions'], (entry, index) => known(entry, CAPABILITY_PERMISSION, `capabilities.permissions[${index}]`))
  each(capabilities['permissionSets'], (set, index) => known(set, PERMISSION_SET, `capabilities.permissionSets[${index}]`))
  for (const [name, section] of entries(capabilities['sections'])) keywords(section, `capabilities.sections.${name}`)
}

type Node = Record<string, unknown>

// What a method and an HTTP endpoint have in common.
function call(definition: Node, path: string): void {
  keywords(definition['params'], `${path}.params`)
  keywords(definition['result'], `${path}.result`)
  for (const [code, error] of entries(definition['errors'])) {
    known(error, ERROR, `${path}.errors.${code}`)
    keywords(error['data'], `${path}.errors.${code}.data`)
    if (isNode(error['decision'])) known(error['decision'], DECISION, `${path}.errors.${code}.decision`)
  }
  requirements(definition['requires'], `${path}.requires`)
}

function requirements(requires: unknown, path: string): void {
  if (!isNode(requires)) return
  known(requires, REQUIREMENTS, path)
  each(requires['memberPermissions'], (entry, index) => known(entry, MEMBER_PERMISSION, `${path}.memberPermissions[${index}]`))
}

function known(node: object, members: readonly string[], path: string): void {
  for (const member of Object.keys(node)) {
    if (!members.includes(member)) refuse(path === '' ? member : `${path}.${member}`, `the member ${JSON.stringify(member)}`)
  }
}

// The keywords of a JSON Schema and of every schema inside it. The names under `properties` are the application's, and
// what `default`, `enum` and `const` hold are values, so neither is read as a keyword.
function keywords(schema: unknown, path: string): void {
  if (!isNode(schema)) return
  for (const keyword of Object.keys(schema)) {
    if (keyword.startsWith(KEYWORD_PREFIX) && !KEYWORDS.has(keyword)) refuse(`${path}.${keyword}`, `the keyword ${JSON.stringify(keyword)}`)
  }
  const {properties, items, additionalProperties} = schema as JsonSchema
  for (const [name, property] of entries(properties)) keywords(property, `${path}.properties.${name}`)
  keywords(items, `${path}.items`)
  keywords(additionalProperties, `${path}.additionalProperties`)
  each(schema['anyOf'], (alternative, index) => keywords(alternative, `${path}.anyOf[${index}]`))
}

function refuse(path: string, part: string): never {
  throw new UnsupportedJsonSchemaError(path, `this version of the generator does not know ${part}. A newer Elarion server `
    + 'package wrote the schema: update @swimmesberger/elarion-client-generator to the version of the server\'s packages.')
}

function isNode(value: unknown): value is Node {
  return typeof value === 'object' && value !== null && !Array.isArray(value)
}

function entries(value: unknown): [string, Node][] {
  return isNode(value) ? Object.entries(value).filter((entry): entry is [string, Node] => isNode(entry[1])) : []
}

function each(value: unknown, visit: (node: Node, index: number) => void): void {
  if (Array.isArray(value)) value.forEach((node, index) => { if (isNode(node)) visit(node, index) })
}
