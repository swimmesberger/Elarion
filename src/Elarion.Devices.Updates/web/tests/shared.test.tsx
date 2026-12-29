// What the module gives to the pages of others and to the application's search (ADR-0317; spec 0164, FR-026 to FR-030), as an
// application composes it: the package's own manifest in a registry that knows where the module is mounted.
import {describe, expect, it} from "vitest"
import {screen, within} from "@testing-library/react"
import {userEvent} from "@testing-library/user-event"
import {contribute, createContributionRegistry} from "@swimmesberger/elarion-contributions"
import {ContributionProvider} from "@swimmesberger/elarion-contributions/react"
import {createLabels} from "@swimmesberger/elarion-ui-headless"
import {operationsSection, shellNavigation, shellRecordPages, shellRelatedLinks, shellSearchProviders} from "@swimmesberger/elarion-ui-headless/react"
import {manifest} from "../src/index.js"
import {UpdatesPage} from "../src/UpdatesPage.js"
import {fakeServer, READ, release, renderPage, rollout} from "./harness.js"

function composed(permissions: readonly string[] = READ) {
  return createContributionRegistry([manifest], {
    isModuleEnabled: () => true,
    hasPermission: (permission: string) => permissions.includes(permission),
    hasRole: () => false,
    isFlagEnabled: () => true,
  }, {mounts: {DeviceUpdates: "/admin/device-updates"}})
}

function search(text: string, fetch: typeof globalThis.fetch, permissions: readonly string[] = READ) {
  const provider = composed(permissions).get(shellSearchProviders)[0]!
  return provider.search(text, {
    signal: new AbortController().signal,
    transport: {rpcUrl: "/rpc", fetch},
    labels: createLabels(),
    can: (permission) => permissions.includes(permission),
  })
}

describe("what the DeviceUpdates module shares", () => {
  it("puts its item into the section of the operator modules, and names its page for a rollout and a release", () => {
    const registry = composed()

    expect(registry.get(shellNavigation).map(({to, section}) => [to, section])).toEqual([["/admin/device-updates", operationsSection.id]])
    expect(registry.get(shellRecordPages).map(({resource, to}) => [resource, to])).toEqual([
      ["deviceUpdates.releases", "/admin/device-updates"], ["deviceUpdates.rollouts", "/admin/device-updates"],
    ])
    // The page needs the rollouts, whatever of it a link is about.
    expect(composed(["deviceUpdates.releases.list"]).get(shellRecordPages)).toEqual([])
  })

  it("finds a rollout and a release by their ids, and asks for nothing else", async () => {
    const server = fakeServer({
      "deviceUpdates.rollouts.list": () => ({items: [rollout()]}),
      "deviceUpdates.releases.list": () => ({items: [release()]}),
    })
    const hit = (id: string) => [{id, title: "greenhouse.valve 1.5.0", to: "~/", module: "DeviceUpdates"}]

    expect(await search(rollout().id.toUpperCase(), server.fetch)).toEqual(hit(rollout().id))
    expect(await search(release().id, server.fetch)).toEqual(hit(release().id))
    expect(await search(release().id, server.fetch, ["deviceUpdates.rollouts.list"])).toEqual([])
    expect(server.of("deviceUpdates.releases.list")).toHaveLength(2)
    expect(await search("1.5.0", server.fetch)).toEqual([])
    expect(server.of("deviceUpdates.rollouts.list")).toHaveLength(3)
  })
})

// Another module and the application, as their manifests say it.
const others = createContributionRegistry([{name: "Others", contributes: [
  contribute(shellRelatedLinks, [{id: "audit", label: "Audit entries", to: "/audit?resource=$resource&id=$id", needs: ["resource", "id"]}]),
  contribute(shellRecordPages, [{id: "devices.device", resource: "devices", to: "/devices/$id"}]),
]}], {isModuleEnabled: () => true, hasPermission: () => true, hasRole: () => false, isFlagEnabled: () => true})

describe("a rollout on the page", () => {
  it("links to what other modules have about it, and to the devices that failed", async () => {
    const server = fakeServer({
      "deviceUpdates.releases.list": () => ({items: []}),
      "deviceUpdates.rollouts.list": () => ({items: [rollout({state: "Failed", progress: {updating: 0, updated: 5, failed: 1, others: 1}})]}),
      "deviceUpdates.rollouts.failures": () => ({items: [{deviceId: "d 1", deviceName: "Valve north", error: "flash is full", at: "2026-06-01T11:00:00Z"}]}),
    })
    renderPage(<ContributionProvider registry={others}><UpdatesPage/></ContributionProvider>, {fetch: server.fetch})

    const item = within(await screen.findByRole("listitem", {name: "greenhouse.valve 1.5.0"}))
    expect(item.getByRole("link", {name: "Audit entries"}).getAttribute("href"))
      .toBe(`/audit?resource=deviceUpdates.rollouts&id=${rollout().id}`)
    await userEvent.click(item.getByRole("button", {name: "Show failures"}))
    expect((await item.findByRole("link", {name: "Valve north"})).getAttribute("href")).toBe("/devices/d%201")
  })
})
