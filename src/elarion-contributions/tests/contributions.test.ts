import {describe, expect, it, vi} from "vitest"
import {
  canCall,
  contribute,
  createCapabilityStore,
  createContributionRegistry,
  createContributionRegistryStore,
  createStaticCapabilities,
  defineExtensionPoint,
  defineModule,
  evaluateWhen,
  place,
  resolveModuleLink,
  resolveModulePath,
  type CapabilityReader,
} from "../src/index.js"

function capabilities(granted: {
  modules?: string[]
  permissions?: string[]
  roles?: string[]
  flags?: string[]
}): CapabilityReader {
  return {
    isModuleEnabled: (name) => granted.modules?.includes(name) ?? false,
    hasPermission: (permission) => granted.permissions?.includes(permission) ?? false,
    hasRole: (role) => granted.roles?.includes(role) ?? false,
    isFlagEnabled: (name) => granted.flags?.includes(name) ?? false,
  }
}

interface Item {
  readonly label: string
}

const point = defineExtensionPoint<Item>("test.point")

describe("evaluateWhen", () => {
  it("passes with no clause", () => {
    expect(evaluateWhen(undefined, capabilities({}))).toBe(true)
  })

  it("ANDs every present field", () => {
    const caps = capabilities({modules: ["A"], permissions: ["a.read"]})
    expect(evaluateWhen({module: "A", permission: "a.read"}, caps)).toBe(true)
    expect(evaluateWhen({module: "A", permission: "a.write"}, caps)).toBe(false)
    expect(evaluateWhen({module: "B", permission: "a.read"}, caps)).toBe(false)
    expect(evaluateWhen({role: "admin"}, caps)).toBe(false)
    expect(evaluateWhen({flag: "beta"}, caps)).toBe(false)
  })
})

describe("canCall", () => {
  const importLedger = {
    requires: {authenticated: true, permissions: ["ledger.write", "ledger.import"], roles: ["Clerk"], serverChecks: true},
  }

  it("allows an anonymous method for anyone", () => {
    expect(canCall({requires: {anonymous: true}}, capabilities({}), {authenticated: false}))
      .toEqual({allowed: true, serverChecks: false})
  })

  it("allows when every permission and role is held, flagging server-only checks", () => {
    const caller = capabilities({permissions: ["ledger.write", "ledger.import"], roles: ["Clerk"]})
    expect(canCall(importLedger, caller)).toEqual({allowed: true, serverChecks: true})
  })

  it("names the first missing permission, then role", () => {
    expect(canCall(importLedger, capabilities({permissions: ["ledger.write"], roles: ["Clerk"]})))
      .toEqual({allowed: false, reason: "permission", missing: "ledger.import"})
    expect(canCall(importLedger, capabilities({permissions: ["ledger.write", "ledger.import"]})))
      .toEqual({allowed: false, reason: "role", missing: "Clerk"})
  })

  it("refuses a signed-out caller from the reader's user or the explicit option", () => {
    const signedOut = {...capabilities({}), user: {isAuthenticated: false}}
    expect(canCall({requires: {authenticated: true}}, signedOut)).toEqual({allowed: false, reason: "unauthenticated"})
    expect(canCall({requires: {authenticated: true}}, capabilities({}), {authenticated: false}))
      .toEqual({allowed: false, reason: "unauthenticated"})
    // Without either, an authentication-only method cannot be judged and stays allowed (the server decides).
    expect(canCall({requires: {authenticated: true}}, capabilities({}))).toEqual({allowed: true, serverChecks: false})
  })

  it("allows a method that declares nothing", () => {
    expect(canCall({}, capabilities({}))).toEqual({allowed: true, serverChecks: false})
  })

  describe("permissions with alternatives", () => {
    // As rpcMethodInfo carries [RequirePermission("costTypes", Verbs.Read, AnyOf = [supplierInvoices.read])].
    const listCostTypes = {
      requires: {authenticated: true, permissions: [], anyOfPermissions: [["costTypes.read", "supplierInvoices.read"]], roles: []},
    }

    it("allows a caller holding any one of them", () => {
      for (const held of ["costTypes.read", "supplierInvoices.read"]) {
        expect(canCall(listCostTypes, capabilities({permissions: [held]}))).toEqual({allowed: true, serverChecks: false})
      }
    })

    it("refuses a caller holding none and names the declared permission", () => {
      expect(canCall(listCostTypes, capabilities({permissions: ["costTypes.write"]})))
        .toEqual({allowed: false, reason: "permission", missing: "costTypes.read"})
    })

    it("requires one of every list and a signed-in caller", () => {
      const both = {requires: {anyOfPermissions: [["a.read", "b.read"], ["c.read", "d.read"]]}}
      expect(canCall(both, capabilities({permissions: ["a.read", "b.read"]})))
        .toEqual({allowed: false, reason: "permission", missing: "c.read"})
      expect(canCall(both, capabilities({permissions: ["b.read", "d.read"]}))).toEqual({allowed: true, serverChecks: false})
      expect(canCall(both, capabilities({permissions: ["b.read", "d.read"]}), {authenticated: false}))
        .toEqual({allowed: false, reason: "unauthenticated"})
    })
  })

  describe("member-scoped permissions", () => {
    // As rpcMethodInfo carries [RequirePermissionFor(nameof(Query.Kind), Verbs.Read, AnyOf = [settings.read])].
    const listCustomFields = {
      requires: {
        anonymous: false,
        authenticated: true,
        permissions: [],
        roles: [],
        memberPermissions: [
          {member: ["kind"], permissions: {property: "properties.read", tenant: "tenants.read"}, anyOf: ["settings.read"]},
        ],
        serverChecks: false,
      },
    }

    it("decides from the params: the permission the member's value maps to", () => {
      const caller = capabilities({permissions: ["tenants.read"]})
      expect(canCall(listCustomFields, caller, {params: {kind: "tenant"}})).toEqual({allowed: true, serverChecks: false})
      expect(canCall(listCustomFields, caller, {params: {kind: "property"}}))
        .toEqual({allowed: false, reason: "permission", missing: "properties.read"})
    })

    it("allows any value to a caller holding an anyOf permission, with or without params", () => {
      const caller = capabilities({permissions: ["settings.read"]})
      expect(canCall(listCustomFields, caller, {params: {kind: "property"}})).toEqual({allowed: true, serverChecks: false})
      expect(canCall(listCustomFields, caller)).toEqual({allowed: true, serverChecks: false})
    })

    it("stays conservative without params: allowed only when every value's permission is held", () => {
      expect(canCall(listCustomFields, capabilities({permissions: ["properties.read"]})))
        .toEqual({allowed: false, reason: "params", member: "kind"})
      expect(canCall(listCustomFields, capabilities({permissions: ["properties.read", "tenants.read"]})))
        .toEqual({allowed: true, serverChecks: false})
    })

    it("refuses a value that maps to no permission, a missing member and an inherited key", () => {
      const caller = capabilities({permissions: ["properties.read", "tenants.read"]})
      expect(canCall(listCustomFields, caller, {params: {kind: "lease"}})).toEqual({allowed: false, reason: "params", member: "kind"})
      expect(canCall(listCustomFields, caller, {params: {}})).toEqual({allowed: false, reason: "params", member: "kind"})
      expect(canCall(listCustomFields, caller, {params: {kind: null}})).toEqual({allowed: false, reason: "params", member: "kind"})
      expect(canCall(listCustomFields, caller, {params: {kind: "toString"}}))
        .toEqual({allowed: false, reason: "params", member: "kind"})
    })

    it("reads a nested member by its wire path and refuses a signed-out caller first", () => {
      const notes = {
        requires: {memberPermissions: [{member: ["owner", "kind"], permissions: {property: "properties.read"}}]},
      }
      const caller = capabilities({permissions: ["properties.read"]})
      expect(canCall(notes, caller, {params: {owner: {kind: "property", id: "1"}}})).toEqual({allowed: true, serverChecks: false})
      expect(canCall(notes, caller, {params: {owner: null}})).toEqual({allowed: false, reason: "params", member: "owner.kind"})
      expect(canCall(notes, caller, {authenticated: false, params: {owner: {kind: "property"}}}))
        .toEqual({allowed: false, reason: "unauthenticated"})
    })
  })
})

describe("createContributionRegistry", () => {
  it("returns an empty list for a point nothing contributes to", () => {
    const registry = createContributionRegistry([], capabilities({}))
    expect(registry.get(point)).toEqual([])
  })

  it("filters by the contribution's when clause", () => {
    const manifest = defineModule({
      name: "A",
      contributes: [
        contribute(point, [
          {id: "visible", label: "Visible", when: {permission: "a.read"}},
          {id: "hidden", label: "Hidden", when: {permission: "a.write"}},
        ]),
      ],
    })
    const registry = createContributionRegistry([manifest], capabilities({permissions: ["a.read"]}))
    expect(registry.get(point).map((item) => item.id)).toEqual(["visible"])
  })

  it("ANDs the manifest-level when into every contribution", () => {
    const manifest = defineModule({
      name: "A",
      when: {module: "A"},
      contributes: [contribute(point, [{id: "item", label: "Item"}])],
    })
    expect(
      createContributionRegistry([manifest], capabilities({modules: ["A"]})).get(point)
    ).toHaveLength(1)
    expect(createContributionRegistry([manifest], capabilities({})).get(point)).toHaveLength(0)
  })

  it("orders by order, then id — independent of manifest order", () => {
    const first = defineModule({
      name: "B",
      contributes: [
        contribute(point, [
          {id: "z", label: "Z", order: 10},
          {id: "b.tail", label: "From B", order: 20},
        ]),
      ],
    })
    const second = defineModule({
      name: "A",
      contributes: [
        contribute(point, [
          {id: "a", label: "A", order: 10},
          {id: "a.tail", label: "From A", order: 20},
        ]),
      ],
    })
    const resolve = (manifests: Parameters<typeof createContributionRegistry>[0]) =>
      createContributionRegistry(manifests, capabilities({})).get(point).map((item) => item.label)
    expect(resolve([first, second])).toEqual(["A", "Z", "From A", "From B"])
    expect(resolve([second, first])).toEqual(["A", "Z", "From A", "From B"])
  })

  it("merges contributions to the same point across modules", () => {
    const owner = defineModule({
      name: "Owner",
      contributes: [contribute(point, [{id: "own", label: "Own"}])],
    })
    const contributor = defineModule({
      name: "Contributor",
      contributes: [contribute(point, [{id: "extra", label: "Extra"}])],
    })
    const registry = createContributionRegistry([owner, contributor], capabilities({}))
    expect(registry.get(point).map((item) => item.id)).toEqual(["extra", "own"])
  })

  it("throws when two co-visible contributions to one point share an id", () => {
    const a = defineModule({
      name: "A",
      contributes: [contribute(point, [{id: "same", label: "From A"}])],
    })
    const b = defineModule({
      name: "B",
      contributes: [contribute(point, [{id: "same", label: "From B"}])],
    })
    expect(() => createContributionRegistry([a, b], capabilities({}))).toThrowError(
      /Duplicate contribution id "same" on extension point "test\.point".*module "A".*module "B"/
    )
  })

  it("allows a shared id when a when clause hides one of the pair", () => {
    const a = defineModule({
      name: "A",
      contributes: [contribute(point, [{id: "same", label: "From A"}])],
    })
    const b = defineModule({
      name: "B",
      when: {module: "B"},
      contributes: [contribute(point, [{id: "same", label: "From B"}])],
    })
    const registry = createContributionRegistry([a, b], capabilities({}))
    expect(registry.get(point).map((item) => item.label)).toEqual(["From A"])
  })
})

describe("createCapabilityStore", () => {
  it("delegates every read to the current reader", () => {
    const store = createCapabilityStore(capabilities({modules: ["A"]}))
    expect(store.isModuleEnabled("A")).toBe(true)
    expect(store.isModuleEnabled("B")).toBe(false)

    store.set(capabilities({modules: ["B"], permissions: ["a.read"], roles: ["admin"], flags: ["beta"]}))
    expect(store.isModuleEnabled("A")).toBe(false)
    expect(store.isModuleEnabled("B")).toBe(true)
    expect(store.hasPermission("a.read")).toBe(true)
    expect(store.hasRole("admin")).toBe(true)
    expect(store.isFlagEnabled("beta")).toBe(true)
  })

  it("notifies subscribers on set, and is a no-op for the same reference", () => {
    const reader = capabilities({})
    const store = createCapabilityStore(reader)
    const listener = vi.fn()
    store.subscribe(listener)

    store.set(reader)
    expect(listener).not.toHaveBeenCalled()

    store.set(capabilities({modules: ["A"]}))
    expect(listener).toHaveBeenCalledTimes(1)
  })

  it("stops notifying after unsubscribe", () => {
    const store = createCapabilityStore(capabilities({}))
    const listener = vi.fn()
    const unsubscribe = store.subscribe(listener)

    store.set(capabilities({modules: ["A"]}))
    unsubscribe()
    store.set(capabilities({modules: ["B"]}))

    expect(listener).toHaveBeenCalledTimes(1)
  })

  it("drives a route guard's context.caps without the context being rebuilt", () => {
    // The store's identity is the point: a router context holds it once, and later reads see new answers.
    const store = createCapabilityStore(capabilities({}))
    const context = {caps: store}
    expect(evaluateWhen({module: "A"}, context.caps)).toBe(false)
    store.set(capabilities({modules: ["A"]}))
    expect(evaluateWhen({module: "A"}, context.caps)).toBe(true)
  })
})

describe("createContributionRegistryStore", () => {
  const manifest = defineModule({
    name: "A",
    contributes: [contribute(point, [{id: "beta", label: "Beta", when: {flag: "beta"}}])],
  })

  it("rebuilds when the capability source changes — a contribution appears and disappears", () => {
    const caps = createCapabilityStore(capabilities({}))
    const store = createContributionRegistryStore([manifest], caps)

    expect(store.current.get(point)).toHaveLength(0)

    caps.set(capabilities({flags: ["beta"]}))
    expect(store.current.get(point).map((item) => item.id)).toEqual(["beta"])

    caps.set(capabilities({}))
    expect(store.current.get(point)).toHaveLength(0)
  })

  it("keeps current referentially stable between changes", () => {
    const caps = createCapabilityStore(capabilities({flags: ["beta"]}))
    const store = createContributionRegistryStore([manifest], caps)

    // useSyncExternalStore calls getSnapshot repeatedly per render; an unstable identity would loop forever.
    expect(store.current).toBe(store.current)

    const before = store.current
    caps.set(capabilities({}))
    expect(store.current).not.toBe(before)
  })

  it("notifies subscribers when the source changes, and stops after unsubscribe", () => {
    const caps = createCapabilityStore(capabilities({}))
    const store = createContributionRegistryStore([manifest], caps)
    const listener = vi.fn()
    const unsubscribe = store.subscribe(listener)

    caps.set(capabilities({flags: ["beta"]}))
    expect(listener).toHaveBeenCalledTimes(1)

    unsubscribe()
    caps.set(capabilities({}))
    expect(listener).toHaveBeenCalledTimes(1)
  })

  it("resolves through the pure registry, so a duplicate id still throws — at the read", () => {
    const a = defineModule({name: "A", contributes: [contribute(point, [{id: "same", label: "A"}])]})
    const b = defineModule({name: "B", contributes: [contribute(point, [{id: "same", label: "B"}])]})
    const store = createContributionRegistryStore([a, b], createCapabilityStore(capabilities({})))

    expect(() => store.current).toThrowError(/Duplicate contribution id "same"/)
  })
})

describe("createStaticCapabilities", () => {
  it("defaults modules, permissions, and roles open and flags closed", () => {
    const caps = createStaticCapabilities()
    expect(caps.isModuleEnabled("anything")).toBe(true)
    expect(caps.hasPermission("anything")).toBe(true)
    expect(caps.hasRole("anything")).toBe(true)
    expect(caps.isFlagEnabled("anything")).toBe(false)
  })

  it("accepts an allow-list per axis", () => {
    const caps = createStaticCapabilities({modules: ["core"], flags: ["beta"]})
    expect(caps.isModuleEnabled("core")).toBe(true)
    expect(caps.isModuleEnabled("other")).toBe(false)
    expect(caps.isFlagEnabled("beta")).toBe(true)
    expect(caps.isFlagEnabled("other")).toBe(false)
  })

  it("accepts an explicit on/off map — unlisted names are off", () => {
    const caps = createStaticCapabilities({modules: {core: true, "ai-agent": false}})
    expect(caps.isModuleEnabled("core")).toBe(true)
    expect(caps.isModuleEnabled("ai-agent")).toBe(false)
    expect(caps.isModuleEnabled("unlisted")).toBe(false)
  })

  it('accepts "all"', () => {
    const caps = createStaticCapabilities({flags: "all"})
    expect(caps.isFlagEnabled("anything")).toBe(true)
  })

  it("drives registry resolution like any other reader", () => {
    const manifest = defineModule({
      name: "A",
      when: {module: "A"},
      contributes: [contribute(point, [{id: "item", label: "Item", when: {flag: "beta"}}])],
    })
    const off = createContributionRegistry([manifest], createStaticCapabilities())
    expect(off.get(point)).toHaveLength(0)
    const on = createContributionRegistry([manifest], createStaticCapabilities({flags: ["beta"]}))
    expect(on.get(point)).toHaveLength(1)
  })
})

describe("module-relative paths (spec 0050)", () => {
  interface NavItem {
    readonly label: string
    readonly to: string
  }

  const navigation = defineExtensionPoint<NavItem>("test.navigation", {paths: ["to"]})
  const unmarked = defineExtensionPoint<NavItem>("test.unmarked")
  const all = createStaticCapabilities()

  function timeTracking(...items: Array<NavItem & { id: string; when?: { module?: string } }>) {
    return defineModule({name: "TimeTracking", contributes: [contribute(navigation, items)]})
  }

  it("given `to: \"~/\"` and the module mounted at /hours, its to is /hours (FR-001)", () => {
    const registry = createContributionRegistry([timeTracking({id: "time", label: "Time", to: "~/"})], all, {
      mounts: {TimeTracking: "/hours"},
    })
    expect(registry.get(navigation).map((item) => item.to)).toEqual(["/hours"])
  })

  it("given `to: \"~/entries\"` and the module mounted at /hours, its to is /hours/entries (FR-001)", () => {
    const registry = createContributionRegistry([timeTracking({id: "entries", label: "Entries", to: "~/entries"})], all, {
      mounts: {TimeTracking: "/hours"},
    })
    expect(registry.get(navigation)[0]?.to).toBe("/hours/entries")
  })

  it("joins with one slash, whatever the mount (FR-001)", () => {
    expect(resolveModulePath("~", "/hours")).toBe("/hours")
    expect(resolveModulePath("~/", "/hours/")).toBe("/hours")
    expect(resolveModulePath("~/entries", "/hours/")).toBe("/hours/entries")
    expect(resolveModulePath("~/", "/")).toBe("/")
    expect(resolveModulePath("~/?day=1", "/hours/")).toBe("/hours?day=1")
    expect(resolveModulePath("~/?day=1", "/")).toBe("/?day=1")
    expect(resolveModulePath("~/entries", "/")).toBe("/entries")
  })

  it("given the application's own item with `to: \"/clients\"`, its to stays /clients (FR-002)", () => {
    const clients = defineModule({
      name: "Clients",
      contributes: [contribute(navigation, [{id: "clients", label: "Clients", to: "/clients"}])],
    })
    const registry = createContributionRegistry([clients], all, {mounts: {}})
    expect(registry.get(navigation)[0]?.to).toBe("/clients")
    expect(resolveModulePath("/clients", "/hours")).toBe("/clients")
    expect(resolveModulePath("./entries", "/hours")).toBe("./entries")
  })

  it("given a point with paths [\"to\"], `to: \"~/\"` is resolved and `label: \"~/x\"` left as written (FR-004)", () => {
    const registry = createContributionRegistry([timeTracking({id: "time", label: "~/x", to: "~/"})], all, {
      mounts: {TimeTracking: "/hours"},
    })
    expect(registry.get(navigation)[0]).toMatchObject({label: "~/x", to: "/hours"})
  })

  it("given a point without paths, a field starting with ~ is left as written (FR-004)", () => {
    const manifest = defineModule({
      name: "TimeTracking",
      contributes: [contribute(unmarked, [{id: "time", label: "Time", to: "~/"}])],
    })
    expect(unmarked.paths).toBeUndefined()
    expect(createContributionRegistry([manifest], all).get(unmarked)[0]?.to).toBe("~/")
  })

  it("given a module whose routes are not registered, the registry fails naming the contribution, the module and the fix (FR-006)", () => {
    const manifests = [timeTracking({id: "time-tracking.time", label: "Time", to: "~/"})]
    expect(() => createContributionRegistry(manifests, all, {mounts: {Help: "/help"}})).toThrow(
      /"time-tracking\.time" of module "TimeTracking" on extension point "test\.navigation".*not mounted.*moduleMounts\(router\)/
    )
  })

  it("given a registry built without mounts, it fails the same way (FR-006)", () => {
    expect(() => createContributionRegistry([timeTracking({id: "time", label: "Time", to: "~/"})], all)).toThrow(
      /module "TimeTracking".*not mounted/
    )
  })

  it("given an item its when clause hides, the registry fails all the same (FR-006)", () => {
    const hidden = timeTracking({id: "time", label: "Time", to: "~/", when: {module: "TimeTracking"}})
    expect(() => createContributionRegistry([hidden], capabilities({}))).toThrow(/not mounted/)
  })

  it("given a manifest its when clause hides, the registry fails all the same (FR-006)", () => {
    const manifest = defineModule({
      name: "TimeTracking",
      when: {module: "TimeTracking"},
      contributes: [contribute(navigation, [{id: "time", label: "Time", to: "~/"}])],
    })
    expect(() => createContributionRegistry([manifest], capabilities({}))).toThrow(/not mounted/)
  })

  it("given a path starting with ~ but not ~/, the registry fails (FR-014)", () => {
    expect(() =>
      createContributionRegistry([timeTracking({id: "time", label: "Time", to: "~entries"})], all, {
        mounts: {TimeTracking: "/hours"},
      })
    ).toThrow(/"~entries" in "to", which is neither absolute nor module-relative: write "~\/entries"/)
  })

  it("given no mounts and no module-relative path, items resolve as before (FR-013)", () => {
    const item = {id: "clients", label: "Clients", to: "/clients"}
    const manifest = defineModule({name: "Clients", contributes: [contribute(navigation, [item])]})
    expect(createContributionRegistry([manifest], all).get(navigation)[0]).toBe(item)
  })

  it("keeps the manifest a module wrote unchanged", () => {
    const item = {id: "time", label: "Time", to: "~/"}
    createContributionRegistry([timeTracking(item)], all, {mounts: {TimeTracking: "/hours"}})
    expect(item.to).toBe("~/")
  })

  it("forwards the mounts on every rebuild of the store (FR-005)", () => {
    const caps = createCapabilityStore(createStaticCapabilities())
    const store = createContributionRegistryStore([timeTracking({id: "time", label: "Time", to: "~/"})], caps, {
      mounts: {TimeTracking: "/hours"},
    })
    expect(store.current.get(navigation)[0]?.to).toBe("/hours")
    caps.set(createStaticCapabilities({modules: ["TimeTracking"]}))
    expect(store.current.get(navigation)[0]?.to).toBe("/hours")
  })
})

describe("module links (spec 0062)", () => {
  const mounts = {Clients: "/clients", TimeTracking: "/admin/hours/"}

  it("resolves a module's path against its mount and substitutes the params (FR-004)", () => {
    expect(resolveModuleLink("~/$clientId", {module: "Clients", params: {clientId: 42}}, mounts)).toBe("/clients/42")
    expect(resolveModuleLink("~/", {module: "Clients"}, mounts)).toBe("/clients")
    expect(resolveModuleLink("~/week/$day", {module: "TimeTracking", params: {day: "2026-12-14"}}, mounts)).toBe(
      "/admin/hours/week/2026-12-14"
    )
  })

  it("encodes a param and substitutes the params of a path without a module", () => {
    expect(resolveModuleLink("~/$clientId", {module: "Clients", params: {clientId: "a/b c"}}, mounts)).toBe("/clients/a%2Fb%20c")
    expect(resolveModuleLink("/invoices/$id", {params: {id: 7}}, mounts)).toBe("/invoices/7")
    expect(resolveModuleLink("/invoices", {}, {})).toBe("/invoices")
  })

  it("throws for a module that is not mounted, naming it (FR-006)", () => {
    expect(() => resolveModuleLink("~/", {module: "Invoicing"}, mounts)).toThrow(/"Invoicing".*not mounted/)
  })

  it("throws for a param without a value, naming it (FR-006)", () => {
    expect(() => resolveModuleLink("~/$clientId", {module: "Clients"}, mounts)).toThrow(/param "clientId"/)
    expect(() => resolveModuleLink("~/$clientId", {module: "Clients", params: {other: 1}}, mounts)).toThrow(/clientId/)
  })

  it("throws for a module's absolute path and for a module-relative path without a module", () => {
    expect(() => resolveModuleLink("/clients", {module: "Clients"}, mounts)).toThrow(/~\//)
    expect(() => resolveModuleLink("~/", {}, mounts)).toThrow(/names no module/)
  })
})

describe("placements (spec 0063)", () => {
  interface NavItem {
    readonly label: string
    readonly to: string
    readonly section?: string
  }
  const nav = defineExtensionPoint<NavItem>("test.nav", {paths: ["to"]})
  const clients = defineModule({
    name: "Clients",
    contributes: [contribute(nav, [{id: "clients", label: "Clients", to: "/clients", order: 10}])],
  })
  const time = defineModule({
    name: "TimeTracking",
    contributes: [contribute(nav, [
      {id: "time-tracking.time", label: "Time", to: "~/", order: 30, when: {permission: "timeTracking.listEntries"}},
    ])],
  })
  const invoicing = defineModule({
    name: "Invoicing",
    contributes: [contribute(nav, [{id: "invoices", label: "Invoices", to: "/invoices", order: 20}])],
  })
  const manifests = [clients, time, invoicing]
  const everyone = capabilities({permissions: ["timeTracking.listEntries"]})
  const mounts = {TimeTracking: "/hours"}
  const ids = (registry: ReturnType<typeof createContributionRegistry>) => registry.get(nav).map((item) => item.id)

  it("given an order for a module's item, the item takes that rank (FR-008)", () => {
    const registry = createContributionRegistry(manifests, everyone, {
      mounts,
      placements: [place(nav, {"time-tracking.time": {order: 15}})],
    })
    expect(ids(registry)).toEqual(["clients", "time-tracking.time", "invoices"])
  })

  it("given a field of the point's payload, the item takes it and keeps the rest (FR-009)", () => {
    const registry = createContributionRegistry(manifests, everyone, {
      mounts,
      placements: [place(nav, {"time-tracking.time": {section: "work", label: "Hours"}})],
    })
    const item = registry.get(nav).find((each) => each.id === "time-tracking.time")
    expect(item).toMatchObject({section: "work", label: "Hours", to: "/hours", order: 30})
  })

  it("given hidden, the item is left out for every caller (FR-010)", () => {
    const registry = createContributionRegistry(manifests, everyone, {
      mounts,
      placements: [place(nav, {invoices: {hidden: true}})],
    })
    expect(ids(registry)).toEqual(["clients", "time-tracking.time"])
  })

  it("keeps the module's when: a placed item stays hidden from a caller without the permission (FR-010)", () => {
    const registry = createContributionRegistry(manifests, capabilities({}), {
      mounts,
      placements: [place(nav, {"time-tracking.time": {order: 1}})],
    })
    expect(ids(registry)).toEqual(["clients", "invoices"])
  })

  it("given an id no module contributes to the point, it throws and lists the point's ids (FR-011)", () => {
    expect(() => createContributionRegistry(manifests, everyone, {
      mounts,
      placements: [place(nav, {"time-tracking": {order: 1}})],
    })).toThrow(
      'A placement on extension point "test.nav" names contribution "time-tracking", which no module contributes there; ' +
      'its contributions are "clients", "invoices", "time-tracking.time".'
    )
  })

  it("counts a contribution the caller does not see, so the check does not depend on who is signed in (FR-011)", () => {
    expect(() => createContributionRegistry(manifests, capabilities({}), {
      mounts,
      placements: [place(nav, {"time-tracking.time": {order: 1}})],
    })).not.toThrow()
  })

  it("given two placements of one id on one point, it throws (FR-011)", () => {
    expect(() => createContributionRegistry(manifests, everyone, {
      mounts,
      placements: [place(nav, {invoices: {order: 1}}), place(nav, {invoices: {order: 2}})],
    })).toThrow('Two placements on extension point "test.nav" name contribution "invoices": place it once.')
  })

  it("types a placement against the point's payload", () => {
    // @ts-expect-error — NavItem has no field "colour".
    place(nav, {clients: {colour: "red"}})
    // @ts-expect-error — a section is a string.
    place(nav, {clients: {section: 3}})
    expect(true).toBe(true)
  })
})
