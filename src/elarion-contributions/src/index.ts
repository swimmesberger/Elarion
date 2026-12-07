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
 * server evaluates; a refused one names the first unmet requirement, so the UI can explain itself.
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
  const roles = requires.roles ?? []
  const memberPermissions = requires.memberPermissions ?? []
  const needsSession = requires.authenticated === true || permissions.length > 0 || roles.length > 0 ||
    memberPermissions.length > 0 || serverChecks
  const authenticated = options.authenticated ?? caller.user?.isAuthenticated
  if (needsSession && authenticated === false) return {allowed: false, reason: 'unauthenticated'}

  for (const permission of permissions) {
    if (!caller.hasPermission(permission)) return {allowed: false, reason: 'permission', missing: permission}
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
  /** Phantom type markers only — nothing is ever stored under these keys. */
  readonly [CONTRIBUTION]?: TItem
  readonly [SLOT_CONTEXT]?: TContext
}

export function defineExtensionPoint<TItem, TContext = void>(id: string): ExtensionPoint<TItem, TContext> {
  return {id}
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
  capabilities: CapabilityReader
): ContributionRegistry {
  const byPoint = new Map<string, Array<{ item: Contribution<unknown>; module: string }>>()
  for (const manifest of manifests) {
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
  source: CapabilitySource
): ContributionRegistryStore {
  const listeners = new Set<() => void>()
  let resolved: ContributionRegistry | undefined

  source.subscribe(() => {
    resolved = undefined
    for (const listener of [...listeners]) listener()
  })

  return {
    get current() {
      if (resolved === undefined) resolved = createContributionRegistry(manifests, source)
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

  defineExtensionPoint<TItem, TContext = void>(id: string): ExtensionPoint<TItem, TContext>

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
