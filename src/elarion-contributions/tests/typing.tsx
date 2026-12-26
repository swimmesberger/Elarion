// The compile-time contract of the vocabulary typing (the issue #71 guarantees): checked by
// `npm run typecheck` (and `npm test`), never executed. A regression shows up either as a real type
// error or as an unused `@ts-expect-error` (TS2578) — both fail the build. Assertions that must ERROR
// keep the offending expression on a single line so the directive covers it.
import type { ReactNode } from "react"
import {
  createCapabilityStore,
  createContributionKit,
  type MergeVocabularies,
  createContributionRegistry,
  createContributionRegistryStore,
  createStaticCapabilities,
  type CapabilitySource,
  type ContextOf,
  type Contribution,
  type ExtensionPoint,
  type ItemOf,
  type ModuleManifest,
  type WhenClause,
} from "../src/index.js"
import { ContributionProvider, ExtensionSlot } from "../src/react.js"
import { provideContributions } from "../src/angular.js"
import { createRouteGuards } from "../src/tanstack-router.js"

type Expect<T extends true> = T
type Equal<A, B> = (<T>() => T extends A ? 1 : 2) extends <T>() => T extends B ? 1 : 2 ? true : false

// ─── A partial, module-only vocabulary (the no-auth shape): omitted axes reject every value ─────────
interface ModuleOnlyVocabulary {
  module: "core" | "ai-agent"
}

const kit = createContributionKit<ModuleOnlyVocabulary>()
interface SidebarItem {
  readonly label: string
}
const sidebarItems = kit.defineExtensionPoint<SidebarItem>("platform.sidebar")

export const validModuleOnly = kit.defineModule({
  name: "core",
  when: { module: "core" },
  contributes: [kit.contribute(sidebarItems, [{ id: "core.home", label: "Home" }])],
})

// A typo'd module name is a compile error — not a silently hidden item.
// @ts-expect-error out-of-vocabulary module name
export const moduleTypo: WhenClause<ModuleOnlyVocabulary> = { module: "Typo-Module" }

// An axis the vocabulary does not declare rejects every value.
// @ts-expect-error the vocabulary declares no permission axis
export const strayPermission: WhenClause<ModuleOnlyVocabulary> = { permission: "anything" }
// @ts-expect-error the vocabulary declares no flag axis
export const strayFlag: WhenClause<ModuleOnlyVocabulary> = { flag: "anything" }

// `never`-declared axes (the pre-partial-vocabulary spelling) behave the same.
interface NeverAxesVocabulary {
  module: "Stacks"
  permission: never
  flag: never
  role: never
}
// @ts-expect-error a `never` axis rejects every value
export const neverAxis: WhenClause<NeverAxesVocabulary> = { permission: "anything" }

// UI-only module names stay expressible: `name` is an identity, not a capability lookup.
export const uiOnly = kit.defineModule({ name: "ui-only-module", contributes: [] })

// ─── A full generated-style vocabulary: every axis strictly checked ──────────────────────────────────
interface FullVocabulary {
  module: "Clients" | "Invoicing"
  permission: "clients.read" | "invoices.read" | "invoices.write"
  flag: "beta"
  role: "admin"
}

export const fullClause: WhenClause<FullVocabulary> = {
  module: "Invoicing",
  permission: "invoices.read",
  flag: "beta",
  role: "admin",
}
// @ts-expect-error a typo'd permission is a compile error (the documented guarantee)
export const permissionTypo: WhenClause<FullVocabulary> = { permission: "invocies.read" }

// ─── The unbound default stays permissive (plain strings) for kit-less usage ─────────────────────────
export const unbound: WhenClause = { module: "anything", permission: "any", flag: "x", role: "y" }

// ─── Vocabulary-bound manifests feed the registry without casts ──────────────────────────────────────
const manifests: ReadonlyArray<ModuleManifest<ModuleOnlyVocabulary>> = [validModuleOnly]
export const registry = createContributionRegistry(manifests, createStaticCapabilities())

// ─── ItemOf / ContextOf extract the point's declared types ───────────────────────────────────────────
interface Stack {
  readonly id: number
}
interface StackTabContext {
  readonly stack: Stack
}
interface StackTab {
  readonly label: string
  readonly component: (context: ContextOf<typeof stackDetailTabs>) => ReactNode
}
const stackDetailTabs = kit.defineExtensionPoint<StackTab, StackTabContext>("stacks.detailTabs")

export type ItemExtracts = Expect<Equal<ItemOf<typeof stackDetailTabs>, StackTab>>
export type ContextExtracts = Expect<Equal<ContextOf<typeof stackDetailTabs>, StackTabContext>>
export type VoidContextExtracts = Expect<Equal<ContextOf<typeof sidebarItems>, void>>

// ─── ExtensionSlot: the context-free form and the typed slot-context form ────────────────────────────
declare const stack: Stack

// Context-free (void point): the render prop takes only the item — unchanged from before.
export const slotVoid = <ExtensionSlot point={sidebarItems} render={(item) => item.label} />

// Context-free on a context-declaring point stays legal: inert rendering, context handed at invocation.
export const slotInert = <ExtensionSlot point={stackDetailTabs} render={(tab) => tab.label} />

// The typed form: `context` is checked against the point's declaration and reaches `render`.
export const slotWithContext = (
  <ExtensionSlot
    point={stackDetailTabs}
    context={{ stack }}
    render={(tab, context) => tab.component(context)}
  />
)

// Asking for the context without supplying it is a compile error.
// @ts-expect-error a two-argument render requires the context prop
export const slotMissingContext = <ExtensionSlot point={stackDetailTabs} render={(tab, context) => tab.component(context)} />

// Supplying a context the point did not declare is a compile error.
// @ts-expect-error the context shape must match the point's declaration
export const slotWrongContext = <ExtensionSlot point={stackDetailTabs} context={{ wrong: true }} render={(tab, context) => tab.component(context)} />

// ─── Route guards share the same strict clause typing ────────────────────────────────────────────────
const { redirectUnless } = createRouteGuards<ModuleOnlyVocabulary>()
export const guard = redirectUnless({ module: "ai-agent" }, "/")
// @ts-expect-error a typo'd module name in a route guard is a compile error too
export const guardTypo = redirectUnless({ module: "ai-agnet" }, "/")

// The contribution type stays assignable across vocabularies (bound → base) for interop helpers.
export const widened: Contribution<SidebarItem> = { id: "core.home", label: "Home" }
export const pointWidens: ExtensionPoint<SidebarItem, unknown> = sidebarItems

// ─── Reactive snapshot: the store forms are accepted everywhere a registry is (ADR-0074) ─────────────
const capabilityStore = createCapabilityStore(createStaticCapabilities())
export const registryStore = createContributionRegistryStore(manifests, capabilityStore)

// A capability store is itself a reader, so it drops into a router context unchanged.
export const routerContext: { caps: Parameters<typeof createContributionRegistry>[1] } = { caps: capabilityStore }

// Both bindings accept a plain registry and a store.
export const providerWithRegistry = <ContributionProvider registry={registry}>{null}</ContributionProvider>
export const providerWithStore = <ContributionProvider registry={registryStore}>{null}</ContributionProvider>
export const angularWithRegistry = provideContributions(registry)
export const angularWithStore = provideContributions(registryStore)

// ─── The generated session store satisfies CapabilitySource *structurally* ───────────────────────────
// Mirrors the `SessionCapabilitiesStore` interface the Elarion client generator emits (`session-client.ts`).
// Neither package imports the other; this assertion is what pins the shared shape from this side.
interface GeneratedSessionCapabilitiesStore {
  readonly current: { readonly user: { readonly id: string } } | undefined
  refresh(): Promise<unknown>
  subscribe(listener: () => void): () => void
  isModuleEnabled(name: "Clients" | "Invoicing" | (string & {})): boolean
  hasPermission(permission: "clients.read" | (string & {})): boolean
  hasRole(role: "admin" | (string & {})): boolean
  isFlagEnabled(name: "beta" | (string & {})): boolean
  getVariant(name: "beta" | (string & {})): string | undefined
  getSection<K extends "tenant">(name: K): { readonly name: string } | undefined
}
declare const generatedSessionStore: GeneratedSessionCapabilitiesStore

export const sessionStoreIsACapabilitySource: CapabilitySource = generatedSessionStore
export const sessionStoreDrivesTheRegistry = createContributionRegistryStore(
  manifests,
  generatedSessionStore
)

// ─── Path fields (spec 0050): an extension point names only string fields of its payload as paths ──────────────────
interface PathItem {
  readonly label: string
  readonly to: string
  readonly href?: string
  readonly order: number
  readonly run?: () => void
}
export const pathPoint = kit.defineExtensionPoint<PathItem>("platform.paths", { paths: ["to", "href"] })
// @ts-expect-error a number field is not a path
export const numberPath = kit.defineExtensionPoint<PathItem>("platform.paths", { paths: ["order"] })
// @ts-expect-error a function field is not a path
export const functionPath = kit.defineExtensionPoint<PathItem>("platform.paths", { paths: ["run"] })
// @ts-expect-error a field the payload does not have
export const unknownPath = kit.defineExtensionPoint<PathItem>("platform.paths", { paths: ["target"] })

// ─── Merged vocabularies (spec 0062, FR-009): a UI package gating on a module it depends on ─────────────────────
interface ClientsVocabulary { module: "Clients"; permission: "clients.list"; flag: never; role: never }
interface TimeTrackingVocabulary { module: "TimeTracking"; permission: "timeTracking.book"; flag: "timeTracking.timer"; role: never }
const mergedKit = createContributionKit<MergeVocabularies<[ClientsVocabulary, TimeTrackingVocabulary]>>()
const mergedPoint = mergedKit.defineExtensionPoint<{ readonly id: string }>("typing.merged")

mergedKit.contribute(mergedPoint, [
  {id: "own", when: {module: "Clients", permission: "clients.list"}},
  {id: "dependency", when: {module: "TimeTracking", permission: "timeTracking.book", flag: "timeTracking.timer"}},
])
// @ts-expect-error a third module's permission is in neither vocabulary
mergedKit.contribute(mergedPoint, [{id: "third", when: {permission: "invoices.create"}}])
// @ts-expect-error no merged vocabulary has a role
mergedKit.contribute(mergedPoint, [{id: "role", when: {role: "admin"}}])

// A vocabulary that omits an axis contributes nothing to it.
type Partial1 = MergeVocabularies<[{ module: "A" }, { module: "B"; permission: "b.read" }]>
export type MergedAxesAreUnions = [
  Partial1["module"] extends "A" | "B" ? ("A" | "B" extends Partial1["module"] ? true : never) : never,
  Partial1["permission"] extends "b.read" ? ("b.read" extends Partial1["permission"] ? true : never) : never,
  [Partial1["flag"]] extends [never] ? true : never,
]
export const mergedAxesAreUnions: MergedAxesAreUnions = [true, true, true]
