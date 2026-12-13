import type {RpcCapabilityPermission, RpcSchemaCapabilities} from './schema.js'

const q = (value: string): string => JSON.stringify(value)

/**
 * Whose vocabulary a section declares. An application's (the session client) falls back to `string` on an axis the
 * schema names nothing on, so its accessors keep their pre-vocabulary signatures; a module's (`vocabulary.ts`) types
 * such an axis as `never`, so a `when` clause naming a capability the module does not have fails to compile.
 */
export type VocabularyScope = 'application' | 'module'

/** The names of a vocabulary section, each axis sorted by code unit. */
export interface VocabularyNames {
  modules: string[]
  flags: string[]
  permissions: RpcCapabilityPermission[]
  roles: string[]
}

const byCodeUnit = (a: string, b: string): number => (a < b ? -1 : a > b ? 1 : 0)

/** The vocabulary of an application's schema: every module, flag, permission and role its capabilities block names. */
export function applicationVocabulary(capabilities: RpcSchemaCapabilities | undefined): VocabularyNames {
  const modules = capabilities?.modules ?? {}
  return {
    modules: Object.keys(modules).sort(byCodeUnit),
    flags: sortedNames(Object.values(modules).flatMap((m) => m.features ?? [])),
    ...permissionsAndRoles(capabilities),
  }
}

/**
 * The vocabulary of a module schema: the module the schema was exported for (its top-level `module`), the flags its
 * entry in the capabilities block exposes, and the schema's permissions and roles, which a module schema holds for that
 * module alone. The export refuses a module with no operation on the wire, and a module switched off has none, so the
 * module's entry is there whenever the schema is.
 */
export function moduleVocabulary(module: string, capabilities: RpcSchemaCapabilities | undefined): VocabularyNames {
  return {
    modules: [module],
    flags: sortedNames(capabilities?.modules?.[module]?.features ?? []),
    ...permissionsAndRoles(capabilities),
  }
}

function permissionsAndRoles(capabilities: RpcSchemaCapabilities | undefined): Pick<VocabularyNames, 'permissions' | 'roles'> {
  return {
    permissions: [...(capabilities?.permissions ?? [])].sort((a, b) => byCodeUnit(a.permission, b.permission)),
    roles: sortedNames(capabilities?.roles ?? []),
  }
}

function sortedNames(names: readonly string[]): string[] {
  return [...new Set(names)].sort(byCodeUnit)
}

type Axis = 'module' | 'flag' | 'permission' | 'role'

/** What a scope writes per axis: the comment above its const object, and the comment and type of its alias when empty. */
interface ScopeText {
  declared: Record<Axis, string>
  empty: Record<Axis, { comment: string; type: 'string' | 'never' }>
}

const SCOPE_TEXT: Record<VocabularyScope, ScopeText> = {
  application: {
    declared: {
      module: 'Module names declared by the backend (enabled at schema-export time).',
      flag: 'Flag/variant names the backend exposes to the client (the union of every client-exposed flag declaration).',
      permission: 'The declared permission catalog, nested by resource → verb (values are the composed claim strings).',
      role: 'Role names declared by the backend ([RequireRole] across enabled modules).',
    },
    empty: {
      module: {comment: 'No module vocabulary in the schema — any string is accepted.', type: 'string'},
      flag: {comment: 'No flag vocabulary in the schema — any string is accepted.', type: 'string'},
      permission: {comment: 'No permission vocabulary in the schema — any string is accepted.', type: 'string'},
      role: {comment: 'No role vocabulary in the schema — any string is accepted.', type: 'string'},
    },
  },
  module: {
    declared: {
      module: 'The module this vocabulary belongs to: the module the schema was exported for.',
      flag: 'Flag/variant names the module exposes to the client.',
      permission: 'The permissions the module\'s operations require, nested by resource → verb (values are the composed claim strings).',
      role: 'Role names the module\'s operations require ([RequireRole]).',
    },
    empty: {
      // Never written: a module schema always names its module.
      module: {comment: 'The schema names no module — no module name is accepted.', type: 'never'},
      flag: {comment: 'The module exposes no flag — no flag name is accepted.', type: 'never'},
      permission: {comment: 'The module declares no permission — no permission name is accepted.', type: 'never'},
      role: {comment: 'The module requires no role — no role name is accepted.', type: 'never'},
    },
  },
}

/**
 * Emits the typed vocabulary section: `Modules`/`Flags`/`Permissions`/`Roles` const objects (only those with
 * entries) plus the `ModuleName`/`FlagName`/`PermissionName`/`RoleName` aliases. An empty axis gets no const object and
 * an alias of `string` (application) or `never` (module), see {@link VocabularyScope}.
 */
export function vocabularySection(names: VocabularyNames, scope: VocabularyScope): string {
  const text = SCOPE_TEXT[scope]
  const sections = [
    nameAxis('module', 'Modules', 'ModuleName', names.modules, text),
    nameAxis('flag', 'Flags', 'FlagName', names.flags, text),
    permissionAxis(names.permissions, text),
    nameAxis('role', 'Roles', 'RoleName', names.roles, text),
  ]
  return sections.map((lines) => lines.join('\n')).join('\n\n')
}

/** An axis of plain names: a const object keyed and valued by name, and the union of its values. */
function nameAxis(axis: Axis, constName: string, typeName: string, names: readonly string[], text: ScopeText): string[] {
  if (names.length === 0) return emptyAxis(axis, typeName, text)
  return [
    `/** ${text.declared[axis]} */`,
    `export const ${constName} = {`,
    ...names.map((name) => `  ${q(name)}: ${q(name)},`),
    '} as const',
    `export type ${typeName} = (typeof ${constName})[keyof typeof ${constName}]`,
  ]
}

/** The permissions, nested by resource and verb, and the union of the composed names. */
function permissionAxis(permissions: readonly RpcCapabilityPermission[], text: ScopeText): string[] {
  if (permissions.length === 0) return emptyAxis('permission', 'PermissionName', text)
  const byResource = new Map<string, Array<{ verb: string; permission: string }>>()
  for (const entry of permissions) {
    const list = byResource.get(entry.resource) ?? []
    list.push({verb: entry.verb, permission: entry.permission})
    byResource.set(entry.resource, list)
  }
  const lines = [`/** ${text.declared.permission} */`, 'export const Permissions = {']
  for (const [resource, entries] of [...byResource.entries()].sort(([a], [b]) => byCodeUnit(a, b))) {
    lines.push(`  ${q(resource)}: {`)
    for (const {verb, permission} of entries) lines.push(`    ${q(verb)}: ${q(permission)},`)
    lines.push('  },')
  }
  lines.push('} as const')
  lines.push(`export type PermissionName = ${permissions.map((p) => q(p.permission)).join(' | ')}`)
  return lines
}

function emptyAxis(axis: Axis, typeName: string, text: ScopeText): string[] {
  const {comment, type} = text.empty[axis]
  return [`/** ${comment} */`, `export type ${typeName} = ${type}`]
}

export interface GenerateVocabularySourceOptions {
  generatedBy: string
  sourceLabel: string
  /** The module the schema was exported for (its top-level `module`). */
  module: string
  capabilities?: RpcSchemaCapabilities
}

/**
 * Emits `vocabulary.ts` for a module schema (ADR-0200): the module's capability vocabulary as constants and literal
 * unions, and `ModuleVocabulary`, which binds a packaged UI module's contribution kit
 * (`createContributionKit<ModuleVocabulary>()`), so its `when` clauses are checked against the capabilities the module
 * has. It imports nothing.
 */
export function generateVocabularySource(options: GenerateVocabularySourceOptions): string {
  const {generatedBy, sourceLabel, module, capabilities} = options
  return `// Auto-generated by ${generatedBy} — DO NOT EDIT
// Source: ${sourceLabel}
// Module: ${module}

${vocabularySection(moduleVocabulary(module, capabilities), 'module')}

/**
 * The module's capability vocabulary, as the contribution kit and the route guards of
 * @swimmesberger/elarion-contributions take it: \`createContributionKit<ModuleVocabulary>()\`.
 */
export interface ModuleVocabulary {
  module: ModuleName
  permission: PermissionName
  flag: FlagName
  role: RoleName
}
`
}
