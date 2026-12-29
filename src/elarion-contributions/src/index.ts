// The contribution kernel of the Elarion frontend module system (ADR-0032): typed extension-point tokens,
// declarative module manifests, and a snapshot-pure resolution step. Framework-free — the React bindings
// live in the `/react` sub-export, and porting them to another view framework is a page of code.
//
// Semantics in one paragraph: a module ships a manifest (plain data plus lazy component references — never
// import-time `register()` calls, which are import-order-dependent, side-effectful, and invisible to
// tree-shaking); an extension point is a typed token whose export from a module's public entry is the
// frontend [ModuleContract]; resolution filters every contribution by its `when` clause (ANDed with the
// owning manifest's module-level `when`) against the capability snapshot and sorts deterministically, so
// the same input always renders the same UI on server and client. `when` is a UX projection, never
// security — the backend's [RequirePermission]/[FeatureGate] remain the enforcement on every call.

/**
 * The capability vocabulary a contribution kit is typed against — supplied by the application from the
 * generated literal unions in `session-client.ts` (ModuleName/PermissionName/FlagName/RoleName). Declare
 * only the axes the application actually has: an omitted (or `never`) axis makes every `when` use of it
 * a compile error, so a no-auth app binding `{ module: ModuleName }` gets a real error on a stray
 * permission/flag/role clause instead of a silently hidden item.
 */
export interface Vocabulary {
  module?: string
  permission?: string
  flag?: string
  role?: string
}

// One axis of a vocabulary, or never when the vocabulary omits it: distributes over a union of vocabularies.
type AxisOfEach<V, K extends keyof Vocabulary> = V extends { readonly [P in K]?: infer T } ? Extract<T, string> : never

/**
 * The vocabulary of several modules: each axis the union of that axis in the vocabularies given (ADR-0214). A UI
 * package that gates a contribution on a module it depends on binds its kit to its own vocabulary merged with that
 * module's, so a `when` clause may name either module's names, and nothing else.
 *
 * @example
 * ```ts
 * import type { ModuleVocabulary } from "./generated/vocabulary.js"
 * import type { ModuleVocabulary as TimeTrackingVocabulary } from "@acme/time-tracking"
 *
 * export const kit = createContributionKit<MergeVocabularies<[ModuleVocabulary, TimeTrackingVocabulary]>>()
 * ```
 */
export type MergeVocabularies<Vs extends ReadonlyArray<Vocabulary>> = {
  module: AxisOfEach<Vs[number], "module">
  permission: AxisOfEach<Vs[number], "permission">
  flag: AxisOfEach<Vs[number], "flag">
  role: AxisOfEach<Vs[number], "role">
}

/**
 * Keeps literal-union autocomplete while accepting out-of-vocabulary names. Used only where a name is an
 * *identity* (a UI-only module's `name`), never where it is a capability lookup — a lookup outside the
 * vocabulary is exactly the drift `when` typing exists to catch.
 */
type Hint<T extends string> = T | (string & {})

/**
 * One `when`-clause axis: exactly the vocabulary's names. `Extract` keeps the unbound default permissive
 * (`Vocabulary`'s optional `string` axes stay plain `string`) while an omitted or `never` axis reduces to
 * `never` — unusable, by design.
 */
type Axis<V extends Vocabulary, K extends keyof Vocabulary> = Extract<V[K], string>

/**
 * The declarative visibility condition of a contribution — the frontend mirror of
 * `[RequirePermission]`/`[RequireRole]`/`[FeatureGate]`: every present field must hold (AND).
 *
 * Axes are checked strictly against the vocabulary: a typo'd or out-of-vocabulary name is a compile
 * error, not a silently hidden item (the evaluator fails closed, so a wrong name would never surface at
 * runtime either). Deliberately stricter than the generated snapshot accessors, which accept
 * `Name | (string & {})`.
 */
export interface WhenClause<V extends Vocabulary = Vocabulary> {
  readonly module?: Axis<V, "module">
  readonly permission?: Axis<V, "permission">
  readonly flag?: Axis<V, "flag">
  readonly role?: Axis<V, "role">
}

/**
 * The snapshot surface resolution reads — structurally satisfied by the `SessionCapabilities` class the
 * Elarion client generator emits, so this package never depends on generated code.
 */
export interface CapabilityReader {
  isModuleEnabled(name: string): boolean

  hasPermission(permission: string): boolean

  hasRole(role: string): boolean

  isFlagEnabled(name: string): boolean
}

/**
 * A {@link CapabilityReader} that can also announce that its answers changed — the reactive half of the
 * snapshot contract (ADR-0074). Structurally satisfied by {@link createCapabilityStore} and by the
 * `createSessionCapabilitiesStore(...)` the Elarion client generator emits, so this package still depends on
 * no generated code.
 *
 * `subscribe` returns its own unsubscribe function. Listeners are notified *after* the new reader is in
 * place, so a listener that reads during the notification already sees the new answers.
 */
export interface CapabilitySource extends CapabilityReader {
  subscribe(listener: () => void): () => void
}

/**
 * A {@link CapabilitySource} whose backing reader can be swapped — the composition root's handle on "the
 * capability snapshot right now".
 */
export interface CapabilityStore extends CapabilitySource {
  /** Swaps the backing reader and notifies subscribers. A no-op when `next` is the current reader. */
  set(next: CapabilityReader): void
}

/**
 * Wraps a reader in a store whose *identity is stable* while its answers change. That stability is the whole
 * point: the store is placed in long-lived contexts once — a TanStack router context (`context.caps`), a DI
 * provider, a closure — and every later read sees the current snapshot without those contexts being rebuilt.
 * Because the store is itself a `CapabilityReader`, nothing downstream needs to know it is reactive:
 * `redirectUnless` re-reads it on every navigation, `evaluateWhen` on every resolution.
 *
 * @example
 * ```ts
 * const caps = createCapabilityStore(createStaticCapabilities({modules: []}))
 * const router = createRouter({routeTree, context: {caps}})       // placed once
 * caps.set(await loadCapabilities())                              // every guard now sees the new answers
 * ```
 */
export function createCapabilityStore(initial: CapabilityReader): CapabilityStore {
  let current = initial
  const listeners = new Set<() => void>()
  return {
    isModuleEnabled: (name) => current.isModuleEnabled(name),
    hasPermission: (permission) => current.hasPermission(permission),
    hasRole: (role) => current.hasRole(role),
    isFlagEnabled: (name) => current.isFlagEnabled(name),
    set(next) {
      // Reference equality, not deep comparison: a reader is an opaque object here, and re-notifying on an
      // identical reference would rebuild every registry for nothing.
      if (next === current) return
      current = next
      // Iterate a copy so a listener that unsubscribes itself during notification cannot skip a sibling.
      for (const listener of [...listeners]) listener()
    },
    subscribe(listener) {
      listeners.add(listener)
      return () => {
        listeners.delete(listener)
      }
    },
  }
}

/**
 * The client-visible requirements of one RPC method — structurally the `requires` member of the
 * `rpcMethodInfo` entries the Elarion client generator emits, so this package never depends on generated code.
 */
export interface CallRequirements {
  /** Any caller may call it (`[AllowAnonymous]`); nothing else applies. */
  readonly anonymous?: boolean
  /** The caller must be signed in. */
  readonly authenticated?: boolean
  /** Every listed permission is required. */
  readonly permissions?: readonly string[]
  /** Of every list any one permission is required (`[RequirePermission(…, AnyOf = […])]` on the server). */
  readonly anyOfPermissions?: readonly (readonly string[])[]
  /** Every listed role is required. */
  readonly roles?: readonly string[]
  /** Every listed member-scoped permission is required; each is decided from the call's params. */
  readonly memberPermissions?: readonly CallMemberPermission[]
  /** The server also checks something a client cannot (a policy, claim or resource rule). */
  readonly serverChecks?: boolean
}

/**
 * One member-scoped permission (`[RequirePermissionFor]` on the server): the params member whose value names the
 * resource, one wire name per segment; the permission each value requires, by the value's wire form; and the
 * permissions any one of which satisfies it instead.
 */
export interface CallMemberPermission {
  readonly member: readonly string[]
  readonly permissions: Readonly<Record<string, string>>
  readonly anyOf?: readonly string[]
}

/**
 * What {@link canCall} reads about the caller: the permission/role half of a {@link CapabilityReader}, plus the
 * signed-in state when the reader exposes it — the generated `SessionCapabilities` does, through `user`.
 */
export interface CallerReader {
  hasPermission(permission: string): boolean

  hasRole(role: string): boolean

  readonly user?: { readonly isAuthenticated: boolean }
}

/** Options of {@link canCall}. */
export interface CanCallOptions {
  /**
   * Whether the caller is signed in, overriding `caller.user`. Pass it when the reader is a store that does not
   * expose the user; without either, a method that only requires authentication is reported as allowed.
   */
  readonly authenticated?: boolean
  /**
   * The params of the call in question, which decide a member-scoped permission. Without them such a permission is
   * decided conservatively: allowed only when the caller holds one of its `anyOf` permissions or the permission of
   * every value.
   */
  readonly params?: unknown
}

/**
 * The outcome of {@link canCall}. An allowed call with `serverChecks` may still be refused by a rule only the
 * server evaluates; a refused one names the first unmet requirement, so the UI can explain itself. Of a requirement with
 * alternatives (`anyOfPermissions`) it names the first permission, the one the server's declaration requires.
 */
export type CallDecision =
  | { readonly allowed: true; readonly serverChecks: boolean }
  | { readonly allowed: false; readonly reason: 'unauthenticated' }
  | { readonly allowed: false; readonly reason: 'permission' | 'role'; readonly missing: string }
  /**
   * A member-scoped permission the params do not decide in the caller's favour: no params were passed, or the member
   * holds no value that maps to a permission. `member` is its dotted wire path.
   */
  | { readonly allowed: false; readonly reason: 'params'; readonly member: string }

/**
 * Decides whether the current caller can call an RPC method, from the method's declared requirements — the one
 * place that replaces a permission list repeated at every call site. Pass an entry of the generated
 * `rpcMethodInfo`. A UX projection like `when`: it greys out or hides an action, while the server authorizes
 * every call.
 *
 * A member-scoped permission is decided from `options.params`: the caller needs the permission the member's value
 * maps to, or one of the `anyOf` permissions. Without params the answer is conservative — allowed only when it holds
 * for every value — and a refusal names the member (`reason: 'params'`).
 *
 * @example
 * ```ts
 * const decision = canCall(rpcMethodInfo['invoices.approve'], capabilities)
 * <button disabled={!decision.allowed}>Approve</button>
 *
 * // A permission that depends on the record kind the call names:
 * canCall(rpcMethodInfo['customFields.list'], capabilities, {params: {kind: 'tenant'}})
 * ```
 */
export function canCall(
  method: { readonly requires?: CallRequirements },
  caller: CallerReader,
  options: CanCallOptions = {}
): CallDecision {
  const requires = method.requires ?? {}
  const serverChecks = requires.serverChecks === true
  if (requires.anonymous === true) return {allowed: true, serverChecks: false}

  const permissions = requires.permissions ?? []
  const anyOfPermissions = requires.anyOfPermissions ?? []
  const roles = requires.roles ?? []
  const memberPermissions = requires.memberPermissions ?? []
  const needsSession = requires.authenticated === true || permissions.length > 0 || anyOfPermissions.length > 0 ||
    roles.length > 0 || memberPermissions.length > 0 || serverChecks
  const authenticated = options.authenticated ?? caller.user?.isAuthenticated
  if (needsSession && authenticated === false) return {allowed: false, reason: 'unauthenticated'}

  for (const permission of permissions) {
    if (!caller.hasPermission(permission)) return {allowed: false, reason: 'permission', missing: permission}
  }
  for (const alternatives of anyOfPermissions) {
    if (!alternatives.some((permission) => caller.hasPermission(permission))) {
      return {allowed: false, reason: 'permission', missing: alternatives[0] ?? ''}
    }
  }
  for (const role of roles) {
    if (!caller.hasRole(role)) return {allowed: false, reason: 'role', missing: role}
  }
  for (const requirement of memberPermissions) {
    const refusal = decideMemberPermission(requirement, caller, options)
    if (refusal !== undefined) return refusal
  }
  return {allowed: true, serverChecks}
}

// A member-scoped permission's refusal, or undefined when the caller satisfies it.
function decideMemberPermission(
  requirement: CallMemberPermission,
  caller: CallerReader,
  options: CanCallOptions
): CallDecision | undefined {
  if ((requirement.anyOf ?? []).some((permission) => caller.hasPermission(permission))) return undefined

  const member = requirement.member.join('.')
  if (options.params === undefined) {
    // Without params only what holds for every value may be allowed.
    const every = Object.values(requirement.permissions)
    return every.length > 0 && every.every((permission) => caller.hasPermission(permission))
      ? undefined
      : {allowed: false, reason: 'params', member}
  }

  const value = readMember(options.params, requirement.member)
  const permission = value === undefined || value === null
    ? undefined
    : ownValue(requirement.permissions, String(value))
  if (permission === undefined) return {allowed: false, reason: 'params', member}
  return caller.hasPermission(permission) ? undefined : {allowed: false, reason: 'permission', missing: permission}
}

function readMember(params: unknown, path: readonly string[]): unknown {
  let value = params
  for (const segment of path) {
    if (typeof value !== 'object' || value === null) return undefined
    value = ownValue(value as Readonly<Record<string, unknown>>, segment)
  }
  return value
}

function ownValue<T>(record: Readonly<Record<string, T>>, key: string): T | undefined {
  return Object.prototype.hasOwnProperty.call(record, key) ? record[key] : undefined
}

export function evaluateWhen(when: WhenClause | undefined, capabilities: CapabilityReader): boolean {
  if (when === undefined) return true
  if (when.module !== undefined && !capabilities.isModuleEnabled(when.module)) return false
  if (when.permission !== undefined && !capabilities.hasPermission(when.permission)) return false
  if (when.role !== undefined && !capabilities.hasRole(when.role)) return false
  if (when.flag !== undefined && !capabilities.isFlagEnabled(when.flag)) return false
  return true
}

/** One axis of {@link createStaticCapabilities}: everything, an allow-list, or an explicit on/off map. */
export type StaticCapabilitySet = "all" | ReadonlyArray<string> | Readonly<Record<string, boolean>>

/**
 * A fixed {@link CapabilityReader} for applications without a session snapshot — self-hosted/no-auth
 * deployments, tests, stories. Modules, permissions, and roles default to `"all"` (a no-auth app shows
 * everything it ships); flags default to none, because a flag-gated contribution should stay hidden until
 * the flag system that owns it exists (`when` stays fail-closed).
 *
 * This is a static snapshot by design, resolved once at composition. When the backend ships the
 * `elarion.session` operation, swap it for the generated `SessionCapabilities` — same structural
 * interface, nothing else changes.
 *
 * @example
 * ```ts
 * // Everything on (e.g. behind an authenticating reverse proxy):
 * const capabilities = createStaticCapabilities()
 * // Env-driven module toggles; permissions/roles open, flags off:
 * const capabilities = createStaticCapabilities({
 *   modules: { core: true, "ai-agent": import.meta.env.VITE_MODULE_AI_AGENT_ENABLED !== "false" },
 * })
 * ```
 */
export function createStaticCapabilities(
  init: {
    readonly modules?: StaticCapabilitySet
    readonly permissions?: StaticCapabilitySet
    readonly roles?: StaticCapabilitySet
    readonly flags?: StaticCapabilitySet
  } = {}
): CapabilityReader {
  return {
    isModuleEnabled: toPredicate(init.modules, true),
    hasPermission: toPredicate(init.permissions, true),
    hasRole: toPredicate(init.roles, true),
    isFlagEnabled: toPredicate(init.flags, false),
  }
}

function toPredicate(
  set: StaticCapabilitySet | undefined,
  enabledByDefault: boolean
): (name: string) => boolean {
  if (set === undefined) return () => enabledByDefault
  if (set === "all") return () => true
  if (Array.isArray(set)) {
    const names = new Set<string>(set)
    return (name) => names.has(name)
  }
  // Array.isArray does not remove ReadonlyArray from the negated union (TS#17002), hence the assertion.
  const map = set as Readonly<Record<string, boolean>>
  return (name) => map[name] === true
}

declare const CONTRIBUTION: unique symbol
declare const SLOT_CONTEXT: unique symbol

/**
 * A typed extension-point token. Exporting one from a module's public entry is the frontend
 * [ModuleContract]: contributors import the token — an explicit, compile-checked, correctly-directed
 * dependency — without pulling the owning module's components into their chunk, because the token is data.
 *
 * `TItem` is the payload the point accepts; `TContext` documents what a slot site supplies to the payload's
 * callbacks or components (`void` for context-free slots like a sidebar).
 */
export interface ExtensionPoint<TItem, TContext = void> {
  /** Globally unique, stable id — convention `{owner}.{point}`, e.g. `"clients.rowActions"`. */
  readonly id: string
  /**
   * The payload fields that hold a path in the application (ADR-0201). The registry resolves a module-relative value
   * of these fields (`"~/"`, `"~/entries"`) against where the application mounted the contributing module.
   */
  readonly paths?: ReadonlyArray<string>
  /** Phantom type markers only — nothing is ever stored under these keys. */
  readonly [CONTRIBUTION]?: TItem
  readonly [SLOT_CONTEXT]?: TContext
}

/** The payload fields of `TItem` that can hold a path: its string fields, optional or not. */
export type PathField<TItem> = {
  [K in keyof TItem]-?: K extends string ? (TItem[K] extends string | undefined ? K : never) : never
}[keyof TItem]

/** Options of {@link defineExtensionPoint}. */
export interface ExtensionPointOptions<TItem> {
  /**
   * The payload fields that hold a path in the application, such as a navigation item's `to`. A contribution may write
   * them relative to its module's routes (`"~/"`), and the registry resolves them against the module's mount
   * (ADR-0201). Other fields reach the slot as written.
   */
  readonly paths?: ReadonlyArray<PathField<TItem>>
}

export function defineExtensionPoint<TItem, TContext = void>(
  id: string,
  options: ExtensionPointOptions<TItem> = {}
): ExtensionPoint<TItem, TContext> {
  return options.paths === undefined || options.paths.length === 0 ? {id} : {id, paths: [...options.paths]}
}

/** The payload type an extension point accepts — `ItemOf<typeof sidebarItems>`. */
export type ItemOf<P extends ExtensionPoint<unknown, unknown>> =
  P extends ExtensionPoint<infer TItem, infer _TContext> ? TItem : never

/**
 * The slot context an extension point declares — `ContextOf<typeof stackDetailTabs>`. Reference it in the
 * point's payload signatures (`component: (context: ContextOf<typeof stackDetailTabs>) => ReactNode`) and
 * receive it from the slot (`<ExtensionSlot context={…}>` in the React bindings), so the payload, the
 * point, and the slot site can never drift apart.
 */
export type ContextOf<P extends ExtensionPoint<unknown, unknown>> =
  P extends ExtensionPoint<infer _TItem, infer TContext> ? TContext : never

/** A single contribution: the point's payload plus identity, ordering, and visibility. */
export type Contribution<TItem, V extends Vocabulary = Vocabulary> = TItem & {
  /**
   * Unique within the point among co-visible contributions (enforced when the registry resolves — ids
   * double as render keys). Prefix with the contributing module's name, e.g. `"invoicing.create-invoice"`,
   * to stay collision-free across modules.
   */
  readonly id: string
  /** Ascending sort rank (default 0); ties break by id. */
  readonly order?: number
  /** Visibility condition, ANDed with the contributing module's manifest-level `when`. */
  readonly when?: WhenClause<V>
}

/** One manifest entry: a point token and the items contributed to it. Built with {@link contribute}. */
export interface ContributionBatch<V extends Vocabulary = Vocabulary> {
  readonly point: ExtensionPoint<unknown, unknown>
  readonly items: ReadonlyArray<Contribution<unknown, V>>
}

/** Types a batch against its point: the items must match the point's declared payload. */
export function contribute<TItem, TContext, V extends Vocabulary = Vocabulary>(
  point: ExtensionPoint<TItem, TContext>,
  items: ReadonlyArray<Contribution<TItem, V>>
): ContributionBatch<V> {
  return {point, items}
}

/**
 * A frontend module's manifest: plain data plus lazy references — the whole surface the composition root
 * sees. Manifests are inspectable without executing module code and testable as plain arrays (the reason
 * VS Code moved contributions into static `package.json` data).
 */
export interface ModuleManifest<V extends Vocabulary = Vocabulary> {
  /** The module's name — its backend [AppModule] name when it mirrors one, any unique name when UI-only. */
  readonly name: Hint<Axis<V, "module">>
  /**
   * Module-level visibility, ANDed into every contribution. A backend-paired module gates itself here once
   * — `when: { module: Modules.X }` — so disabling the backend module removes the whole frontend module;
   * a UI-only module omits it.
   */
  readonly when?: WhenClause<V>
  readonly contributes: ReadonlyArray<ContributionBatch<V>>
}

export function defineModule<V extends Vocabulary = Vocabulary>(manifest: ModuleManifest<V>): ModuleManifest<V> {
  return manifest
}

/**
 * A packaged UI module as the application's composition root sees it (ADR-0165): the `/vite` plugin finds the package
 * among the application's dependencies by the marker `"elarion": { "module": … }` in its package.json, and
 * `virtual:elarion-ui-modules` lists it. The manifest is typed against the default {@link Vocabulary}, which every
 * module's vocabulary is assignable to, so the application's registry takes it beside its own manifests.
 */
export interface PackagedUiModule<TRouteFactory = unknown> {
  /** The package's name. */
  readonly package: string
  /** The module's name, from the marker. */
  readonly module: string
  readonly manifest: ModuleManifest
  /** The module's route factory; with TanStack Router a `RouteFactory` of the `/tanstack-router` sub-export. */
  readonly routes: TRouteFactory
}

/**
 * The module mounts: each module's name with the full path where the application mounted its routes (ADR-0201), such
 * as `{ TimeTracking: "/hours" }`. With TanStack Router, `moduleMounts(router)` of the `/tanstack-router` entry reads
 * them from the route tree; an application on another router builds the record itself.
 */
export type ModuleMounts = Readonly<Record<string, string>>

/** Options of {@link createContributionRegistry} and {@link createContributionRegistryStore}. */
export interface ContributionRegistryOptions {
  /**
   * Where the application mounted each module's routes, which module-relative paths (`"~/"`) resolve against. Without
   * it, a module-relative path is an error.
   */
  readonly mounts?: ModuleMounts
  /**
   * What the application decides about modules' contributions, by point and contribution id: their rank, their other
   * fields and whether they show (ADR-0216). Built with {@link place}.
   */
  readonly placements?: ReadonlyArray<PointPlacements>
}

/**
 * What the application decides about one contribution of a module (ADR-0216): its rank, any field of the point's payload
 * (a navigation item's `section`, say) and whether it shows at all. A field it leaves out keeps the module's value; the
 * contribution's id and its `when` stay the module's.
 */
export type Placement<TItem> = Partial<TItem> & {
  /** Its rank on the point, in place of the module's `order`. */
  readonly order?: number
  /** Leaves the contribution out, whoever is signed in. */
  readonly hidden?: boolean
}

/** The application's placements on one extension point, by contribution id. Built with {@link place}. */
export interface PointPlacements {
  readonly point: ExtensionPoint<unknown, unknown>
  readonly items: Readonly<Record<string, Placement<unknown>>>
}

/**
 * Places modules' contributions to one point, by contribution id, typed against the point's payload: the application's
 * say over where a module's navigation item goes, without editing the module (ADR-0216).
 *
 * @example
 * ```ts
 * createContributionRegistry(manifests, caps, {
 *   mounts: moduleMounts(router),
 *   placements: [place(shellNavigation, {"time-tracking.time": {order: 15, section: "work"}, "help": {hidden: true}})],
 * })
 * ```
 */
export function place<TItem, TContext>(
  point: ExtensionPoint<TItem, TContext>,
  items: Readonly<Record<string, Placement<TItem>>>
): PointPlacements {
  return {point, items}
}

// Applies the application's placements to the manifests. A placement that names no contribution of its point fails, as a
// duplicate contribution id does: placements are static data, so a stale or misspelt id is a data bug that would
// otherwise do nothing. Visibility does not matter: a contribution counts whether or not the caller sees it.
function applyPlacements<V extends Vocabulary>(
  manifests: ReadonlyArray<ModuleManifest<V>>,
  placements: ReadonlyArray<PointPlacements> = []
): ReadonlyArray<ModuleManifest<V>> {
  if (placements.length === 0) return manifests
  const byPoint = new Map<string, Map<string, Placement<unknown>>>()
  for (const {point, items} of placements) {
    let ids = byPoint.get(point.id)
    if (ids === undefined) {
      ids = new Map()
      byPoint.set(point.id, ids)
    }
    for (const [id, placement] of Object.entries(items)) {
      if (ids.has(id)) {
        throw new Error(`Two placements on extension point "${point.id}" name contribution "${id}": place it once.`)
      }
      ids.set(id, placement)
    }
  }

  const contributed = new Map<string, Set<string>>()
  const placed = manifests.map((manifest) => {
    const contributes = manifest.contributes.map((batch) => {
      const ids = byPoint.get(batch.point.id)
      if (ids === undefined) return batch
      let known = contributed.get(batch.point.id)
      if (known === undefined) {
        known = new Set()
        contributed.set(batch.point.id, known)
      }
      const items = batch.items.flatMap((item) => {
        known.add(item.id)
        const placement = ids.get(item.id)
        if (placement === undefined) return [item]
        if (placement.hidden === true) return []
        const {hidden: _hidden, ...fields} = placement
        return [{...item, ...fields} as Contribution<unknown, V>]
      })
      return {point: batch.point, items}
    })
    return {...manifest, contributes}
  })

  for (const [pointId, ids] of byPoint) {
    const known = contributed.get(pointId) ?? new Set<string>()
    for (const id of ids.keys()) {
      if (known.has(id)) continue
      const list = [...known].sort(compareStrings).map((each) => `"${each}"`).join(", ")
      throw new Error(
        `A placement on extension point "${pointId}" names contribution "${id}", which no module contributes there` +
        (list === "" ? "; no module contributes to that point." : `; its contributions are ${list}.`)
      )
    }
  }
  return placed
}

// Whether a path is module-relative: `"~"`, or starting with `"~/"` (ADR-0201).
function isModuleRelativePath(path: string): boolean {
  return path === "~" || path.startsWith("~/")
}

/**
 * Resolves a module-relative path against a module's mount: `"~"` and `"~/"` are the mount, `"~/entries"` the mount
 * joined with `/entries`. Any other path is returned as it is.
 *
 * @example
 * ```ts
 * resolveModulePath("~/entries", "/hours") // "/hours/entries"
 * resolveModulePath("/clients", "/hours")  // "/clients"
 * ```
 */
export function resolveModulePath(path: string, mount: string): string {
  if (!isModuleRelativePath(path)) return path
  const base = mount.replace(/\/+$/, "")
  const rest = path.slice(1).replace(/^\/+/, "")
  // The module's start page, with or without a query: no slash after the mount.
  if (rest === "" || rest.startsWith("?")) return `${base === "" ? "/" : base}${rest}`
  return `${base}/${rest}`
}

/** The values of a link's path params: each `$name` segment of the path, by name. */
export type LinkParams = Readonly<Record<string, string | number>>

/** What {@link resolveModuleLink} needs besides the path. */
export interface ModuleLinkOptions {
  /** The module whose routes the path is relative to (`"~/$clientId"`); the path must then be module-relative. */
  readonly module?: string
  /** The values of the path's `$name` segments, encoded into the path. */
  readonly params?: LinkParams
}

/**
 * The path a link leads to (ADR-0214): with a module, its module-relative path resolved against where the
 * application mounted that module; then each `$name` segment replaced by its param, URI-encoded. This is how one
 * module's UI package links to another's page without knowing its URL: the owner exports a link component that names
 * its own module and path, and the shell's navigation resolves it.
 *
 * Throws when the module is not mounted, when a module's path is not module-relative, when a module-relative path
 * names no module, or when a `$name` segment has no param.
 *
 * @example
 * ```ts
 * resolveModuleLink("~/$clientId", {module: "Clients", params: {clientId: 42}}, {Clients: "/clients"}) // "/clients/42"
 * ```
 */
export function resolveModuleLink(to: string, options: ModuleLinkOptions, mounts: ModuleMounts): string {
  let path = to
  if (options.module !== undefined) {
    const mount = ownValue(mounts, options.module)
    if (mount === undefined) {
      throw new Error(
        `The link to "${to}" of the module "${options.module}" cannot be resolved: the module is not mounted. Call its ` +
        `route factory in the application's route tree, and give the shell a navigation that knows the router ` +
        `(createRouterNavigation(router)).`
      )
    }
    if (!isModuleRelativePath(to)) {
      throw new Error(
        `The link to "${to}" names the module "${options.module}", so its path must be relative to the module's ` +
        `routes: write "~/…".`
      )
    }
    path = resolveModulePath(to, mount)
  } else if (isModuleRelativePath(to)) {
    throw new Error(`The link to "${to}" is relative to a module's routes but names no module: pass its module.`)
  }
  return substituteParams(path, options.params)
}

function substituteParams(path: string, params: LinkParams | undefined): string {
  return path
    .split("/")
    .map((segment) => {
      if (!segment.startsWith("$") || segment.length === 1) return segment
      const name = segment.slice(1)
      const value = params === undefined ? undefined : ownValue(params, name)
      if (value === undefined) {
        throw new Error(`The link to "${path}" has no value for its param "${name}": pass params: { ${name}: … }.`)
      }
      return encodeURIComponent(String(value))
    })
    .join("/")
}

/** The resolved, filtered, deterministically ordered view of every manifest against one snapshot. */
export interface ContributionRegistry {
  get<TItem, TContext>(point: ExtensionPoint<TItem, TContext>): ReadonlyArray<Contribution<TItem>>
}

// Code-unit string comparison — localeCompare would make the resolved order environment-dependent.
function compareStrings(a: string, b: string): number {
  if (a < b) return -1
  if (a > b) return 1
  return 0
}

const EMPTY: ReadonlyArray<Contribution<unknown>> = []

/**
 * Resolves manifests against a capability snapshot. Resolution is eager and pure — the same
 * (manifests, capabilities) input yields the same registry, so a server render and the client hydration
 * produce identical trees. Refreshing the snapshot (login, context change) means building a *new* registry;
 * {@link createContributionRegistryStore} automates exactly that and is what an app with a changing snapshot
 * should use, so this function stays a pure function of its inputs.
 *
 * Resolution validates that no two co-visible contributions to one point share an id (ids double as
 * render keys and as the deterministic tiebreak) and throws on a collision — manifests are static data,
 * so a collision is a data bug that fails fast here rather than corrupting keyed rendering downstream.
 */
export function createContributionRegistry<V extends Vocabulary = Vocabulary>(
  manifests: ReadonlyArray<ModuleManifest<V>>,
  capabilities: CapabilityReader,
  options: ContributionRegistryOptions = {}
): ContributionRegistry {
  const byPoint = new Map<string, Array<{ item: Contribution<unknown>; module: string }>>()
  for (const manifest of resolveModulePaths(applyPlacements(manifests, options.placements), options.mounts)) {
    if (!evaluateWhen(manifest.when, capabilities)) continue
    for (const batch of manifest.contributes) {
      for (const item of batch.items) {
        if (!evaluateWhen(item.when, capabilities)) continue
        const entries = byPoint.get(batch.point.id)
        if (entries === undefined) {
          byPoint.set(batch.point.id, [{item, module: manifest.name}])
        } else {
          entries.push({item, module: manifest.name})
        }
      }
    }
  }

  const resolved = new Map<string, ReadonlyArray<Contribution<unknown>>>()
  for (const [pointId, entries] of byPoint) {
    const contributors = new Map<string, string>()
    for (const entry of entries) {
      const previous = contributors.get(entry.item.id)
      if (previous !== undefined) {
        throw new Error(
          `Duplicate contribution id "${entry.item.id}" on extension point "${pointId}" ` +
          `(contributed by module "${previous}" and module "${entry.module}"). Contribution ids must ` +
          `be unique within a point — prefix with the module name, e.g. "${entry.module}.${entry.item.id}".`
        )
      }
      contributors.set(entry.item.id, entry.module)
    }
    entries.sort(
      (a, b) => (a.item.order ?? 0) - (b.item.order ?? 0) || compareStrings(a.item.id, b.item.id)
    )
    resolved.set(
      pointId,
      entries.map((entry) => entry.item)
    )
  }

  return {
    get<TItem, TContext>(point: ExtensionPoint<TItem, TContext>) {
      return (resolved.get(point.id) ?? EMPTY) as ReadonlyArray<Contribution<TItem>>
    },
  }
}

// Every manifest with the module-relative paths of its contributions resolved against its module's mount (ADR-0201).
// It runs before visibility is evaluated, so a module that is not mounted fails regardless of who is signed in. An item
// without a module-relative path is kept as it is.
function resolveModulePaths<V extends Vocabulary>(
  manifests: ReadonlyArray<ModuleManifest<V>>,
  mounts: ModuleMounts = {}
): ReadonlyArray<ModuleManifest<V>> {
  return manifests.map((manifest) => {
    const mount = ownValue(mounts, manifest.name)
    const contributes = manifest.contributes.map((batch) => {
      const paths = batch.point.paths ?? []
      if (paths.length === 0) return batch
      const items = batch.items.map((item) => {
        let resolved: Record<string, unknown> | undefined
        for (const field of paths) {
          const value = (item as Readonly<Record<string, unknown>>)[field]
          if (typeof value !== "string" || !value.startsWith("~")) continue
          const where = `The contribution "${item.id}" of module "${manifest.name}" on extension point ` +
            `"${batch.point.id}" has the path "${value}" in "${field}"`
          if (!isModuleRelativePath(value)) {
            throw new Error(`${where}, which is neither absolute nor module-relative: write "~/${value.slice(1)}".`)
          }
          if (mount === undefined) {
            throw new Error(
              `${where}, relative to the module's routes, but the module is not mounted. Register its routes ` +
              `(\`...routes(rootRoute)\`), mark the route its route factory hangs under the parent with ` +
              `\`staticData: { elarion: { module: "${manifest.name}" } }\`, and pass ` +
              `\`{ mounts: moduleMounts(router) }\` to the contribution registry.`
            )
          }
          resolved ??= {...item}
          resolved[field] = resolveModulePath(value, mount)
        }
        return resolved === undefined ? item : (resolved as Contribution<unknown, V>)
      })
      return {point: batch.point, items}
    })
    return {...manifest, contributes}
  })
}

/**
 * A live view of the resolved registry: `current` is always the registry for the capability source's present
 * answers, and `subscribe` fires whenever that changes (ADR-0074).
 */
export interface ContributionRegistryStore {
  readonly current: ContributionRegistry
  subscribe(listener: () => void): () => void
}

/**
 * Keeps a resolved registry in step with a {@link CapabilitySource}. Every rebuild goes through the pure
 * {@link createContributionRegistry}, so resolution semantics — `when` filtering, deterministic ordering, the
 * duplicate-id check — are identical whether an app resolves once or a hundred times; this store owns only
 * *when* to re-resolve.
 *
 * Rebuilding is **lazy**: a source notification invalidates the cached registry and notifies subscribers, and
 * the next `current` read resolves. That keeps `current` referentially stable between changes (what
 * `useSyncExternalStore` requires), avoids resolving for a snapshot nobody reads, and keeps a manifest data
 * bug (a duplicate contribution id) throwing at the read that surfaces it rather than inside the notifier.
 *
 * The store subscribes to the source for its lifetime; it is an application-lifetime object created at the
 * composition root, so there is deliberately no disposal ceremony.
 *
 * @example
 * ```ts
 * const caps = createCapabilityStore(createStaticCapabilities({modules: []}))
 * const registry = createContributionRegistryStore(manifests, caps)
 * // <ContributionProvider registry={registry}> — slots re-render when caps.set(...) lands.
 * ```
 */
export function createContributionRegistryStore<V extends Vocabulary = Vocabulary>(
  manifests: ReadonlyArray<ModuleManifest<V>>,
  source: CapabilitySource,
  options: ContributionRegistryOptions = {}
): ContributionRegistryStore {
  const listeners = new Set<() => void>()
  let resolved: ContributionRegistry | undefined

  source.subscribe(() => {
    resolved = undefined
    for (const listener of [...listeners]) listener()
  })

  return {
    get current() {
      if (resolved === undefined) resolved = createContributionRegistry(manifests, source, options)
      return resolved
    },
    subscribe(listener) {
      listeners.add(listener)
      return () => {
        listeners.delete(listener)
      }
    },
  }
}

/** The vocabulary-bound facade of the kernel — created once by the application, imported by every module. */
export interface ContributionKit<V extends Vocabulary> {
  defineModule(manifest: ModuleManifest<V>): ModuleManifest<V>

  defineExtensionPoint<TItem, TContext = void>(
    id: string,
    options?: ExtensionPointOptions<TItem>
  ): ExtensionPoint<TItem, TContext>

  contribute<TItem, TContext>(
    point: ExtensionPoint<TItem, TContext>,
    items: ReadonlyArray<Contribution<TItem, V>>
  ): ContributionBatch<V>
}

/**
 * Binds the kernel to an application's capability vocabulary (the generated literal unions), so every
 * `when` clause is compile-checked against the same catalog the backend enforces — a typo'd permission is
 * a type error, not a silently hidden item. Purely a typing layer with zero runtime cost.
 */
export function createContributionKit<V extends Vocabulary>(): ContributionKit<V> {
  return {defineModule, defineExtensionPoint, contribute}
}
