import {describe, expect, it, vi} from "vitest"
import {createRootRoute, createRoute, createRouter, type AnyRoute} from "@tanstack/react-router"
import {
  contribute,
  createContributionRegistry,
  createStaticCapabilities,
  defineExtensionPoint,
  defineModule,
  type CapabilityReader,
} from "../src/index.js"
import {createRouteFactoryGuards, createRouteGuards, moduleMounts, redirectUnless} from "../src/tanstack-router.js"

function capabilities(granted: boolean): CapabilityReader {
  return {
    isModuleEnabled: () => granted,
    hasPermission: () => granted,
    hasRole: () => granted,
    isFlagEnabled: () => granted,
  }
}

describe("redirectUnless", () => {
  it("passes when the clause holds", () => {
    const guard = redirectUnless({module: "A", permission: "a.read"}, "/")
    expect(() => guard({context: {caps: capabilities(true)}})).not.toThrow()
  })

  it("throws a TanStack redirect to the given target when the clause fails", () => {
    const guard = redirectUnless({module: "A"}, "/home")
    let thrown: unknown
    try {
      guard({context: {caps: capabilities(false)}})
    } catch (error) {
      thrown = error
    }
    // TanStack redirects are Response objects carrying the navigation options.
    expect(thrown).toBeInstanceOf(Response)
    expect((thrown as { options: { to: string } }).options.to).toBe("/home")
  })

  it("is exposed identically through the vocabulary-bound factory", () => {
    const {redirectUnless: bound} = createRouteGuards<{
      module: "A" | "B"
      permission: string
      flag: string
      role: string
    }>()
    const guard = bound({module: "A"}, "/")
    expect(() => guard({context: {caps: capabilities(true)}})).not.toThrow()
  })
})

// A packaged module's route factory, marking its top route with its module's name (ADR-0201).
function timeTrackingRoutes<TParent extends AnyRoute>(parent: TParent, path = "time") {
  const time = createRoute({getParentRoute: () => parent, path, staticData: {elarion: {module: "TimeTracking"}}})
  const entries = createRoute({getParentRoute: () => time, path: "/"})
  return [time.addChildren([entries])] as const
}

describe("moduleMounts (spec 0050)", () => {
  it("reads each marked module's full path from a created router (FR-007)", () => {
    const rootRoute = createRootRoute()
    const clients = createRoute({getParentRoute: () => rootRoute, path: "clients"})
    const router = createRouter({routeTree: rootRoute.addChildren([clients, ...timeTrackingRoutes(rootRoute, "hours")])})
    expect(moduleMounts(router)).toEqual({TimeTracking: "/hours"})
  })

  it("follows a parent with a path of its own (FR-007)", () => {
    const rootRoute = createRootRoute()
    const admin = createRoute({getParentRoute: () => rootRoute, path: "admin"})
    const router = createRouter({routeTree: rootRoute.addChildren([admin.addChildren([...timeTrackingRoutes(admin)])])})
    expect(moduleMounts(router)).toEqual({TimeTracking: "/admin/time"})
  })

  it("is empty when no route is marked", () => {
    const rootRoute = createRootRoute()
    const router = createRouter({routeTree: rootRoute.addChildren([createRoute({getParentRoute: () => rootRoute, path: "/"})])})
    expect(moduleMounts(router)).toEqual({})
  })

  it("fails naming the module and both paths when it is mounted twice (FR-008)", () => {
    const rootRoute = createRootRoute()
    const router = createRouter({
      routeTree: rootRoute.addChildren([...timeTrackingRoutes(rootRoute, "hours"), ...timeTrackingRoutes(rootRoute, "time")]),
    })
    expect(() => moduleMounts(router)).toThrow(/"TimeTracking" is mounted twice, at "\/(hours|time)" and at "\/(hours|time)"/)
  })

  it("given `to: \"~/\"` and timeTracking(adminRoute), the item's to is /admin/time", () => {
    const navigation = defineExtensionPoint<{ readonly label: string; readonly to: string }>("test.navigation", {paths: ["to"]})
    const manifest = defineModule({
      name: "TimeTracking",
      contributes: [contribute(navigation, [{id: "time", label: "Time", to: "~/"}])],
    })
    const rootRoute = createRootRoute()
    const admin = createRoute({getParentRoute: () => rootRoute, path: "admin"})
    const router = createRouter({routeTree: rootRoute.addChildren([admin.addChildren([...timeTrackingRoutes(admin)])])})
    const registry = createContributionRegistry([manifest], createStaticCapabilities(), {mounts: moduleMounts(router)})
    expect(registry.get(navigation)[0]?.to).toBe("/admin/time")
  })

  it("given `to: \"~/\"` and timeTracking(rootRoute, \"hours\") under an admin parent, the item moves with the pages", () => {
    const navigation = defineExtensionPoint<{ readonly label: string; readonly to: string }>("test.navigation", {paths: ["to"]})
    const manifest = defineModule({
      name: "TimeTracking",
      contributes: [contribute(navigation, [{id: "time", label: "Time", to: "~/"}])],
    })
    const rootRoute = createRootRoute()
    const admin = createRoute({getParentRoute: () => rootRoute, path: "admin"})
    const router = createRouter({
      routeTree: rootRoute.addChildren([admin.addChildren([...timeTrackingRoutes(admin, "hours")])]),
    })
    const registry = createContributionRegistry([manifest], createStaticCapabilities(), {mounts: moduleMounts(router)})
    expect(registry.get(navigation)[0]?.to).toBe("/admin/hours")
  })
})

describe("createRouteFactoryGuards (spec 0062)", () => {
  const {redirectUnless: guardFactory} = createRouteFactoryGuards<{ module: "A"; permission: "a.read" }>()

  it("passes when the snapshot in the router context satisfies the clause (FR-007)", () => {
    const guard = guardFactory({module: "A", permission: "a.read"}, "/")
    expect(() => guard({context: {caps: capabilities(true)}})).not.toThrow()
  })

  it("redirects to the target when the clause fails (FR-007)", () => {
    const guard = guardFactory({module: "A"}, "/home")
    let thrown: unknown
    try {
      guard({context: {caps: capabilities(false)}})
    } catch (error) {
      thrown = error
    }
    expect(thrown).toBeInstanceOf(Response)
    expect((thrown as { options: { to: string } }).options.to).toBe("/home")
  })

  it("fails closed without a snapshot in the router context, and warns once (FR-008)", () => {
    const warn = vi.spyOn(console, "warn").mockImplementation(() => {})
    try {
      const guard = guardFactory({}, "/")
      expect(() => guard({context: {}})).toThrow()
      expect(() => guard({context: undefined})).toThrow()
      expect(() => guard({context: {caps: {isModuleEnabled: () => true}}})).toThrow()
      expect(warn).toHaveBeenCalledTimes(1)
      expect(String(warn.mock.calls[0]?.[0])).toContain("no capability snapshot")
    } finally {
      warn.mockRestore()
    }
  })
})
