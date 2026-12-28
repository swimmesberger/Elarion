// What the module gives to the pages of others and to the application's search (ADR-0317; spec 0164, FR-026 to FR-030), as an
// application composes it: the package's own manifest in a registry that knows where the module is mounted.
import {describe, expect, it} from "vitest"
import {screen} from "@testing-library/react"
import {contribute, createContributionRegistry} from "@swimmesberger/elarion-contributions"
import {ContributionProvider} from "@swimmesberger/elarion-contributions/react"
import {createLabels} from "@swimmesberger/elarion-ui-headless"
import {operationsSection, shellNavigation, shellRecordPages, shellRelatedLinks, shellSearchProviders} from "@swimmesberger/elarion-ui-headless/react"
import {manifest} from "../src/index.js"
import {DevicePage} from "../src/DevicePage.js"
import {details, fakeServer, NOTHING_ELSE, problem, READ, renderPage} from "./harness.js"

function composed(permissions: readonly string[] = READ) {
  return createContributionRegistry([manifest], {
    isModuleEnabled: () => true,
    hasPermission: (permission: string) => permissions.includes(permission),
    hasRole: () => false,
    isFlagEnabled: () => true,
  }, {mounts: {Devices: "/admin/devices"}})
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

describe("what the Devices module shares", () => {
  it("puts its item into the section of the operator modules, and names its record page", () => {
    const registry = composed()

    expect(registry.get(shellNavigation).map(({to, section}) => [to, section])).toEqual([["/admin/devices", operationsSection.id]])
    expect(registry.get(shellRecordPages).map(({resource, to}) => [resource, to])).toEqual([["devices", "/admin/devices/$id"]])
    expect(composed(["devices.list"]).get(shellRecordPages)).toEqual([])
  })

  it("finds a device by its id, and asks for nothing else", async () => {
    const found = details()
    const {id} = found.device
    const server = fakeServer({
      "devices.get": (params) => params.id === id ? found : problem(404, "device.not_found", "The device does not exist."),
    })

    expect(await search(id, server.fetch)).toEqual([
      {id, title: "Valve north", description: "greenhouse.valve", to: "~/$deviceId", module: "Devices", params: {deviceId: id}},
    ])
    expect(await search("0190f3a2-0000-7000-8000-ffffffffffff", server.fetch)).toEqual([])
    expect(server.calls).toHaveLength(2)
    expect(await search("Valve", server.fetch)).toEqual([])
    expect(server.calls).toHaveLength(2)
  })
})

// Another module and the application, as their manifests say it.
const others = createContributionRegistry([{name: "Others", contributes: [
  contribute(shellRelatedLinks, [{id: "audit", label: "Audit entries", to: "/audit?resource=$resource&id=$id", needs: ["resource", "id"]}]),
]}], {isModuleEnabled: () => true, hasPermission: () => true, hasRole: () => false, isFlagEnabled: () => true})

describe("a device's page", () => {
  it("links to what other modules have about the device", async () => {
    const shown = details()
    const server = fakeServer({...NOTHING_ELSE, "devices.get": () => shown})
    renderPage(
      <ContributionProvider registry={others}><DevicePage deviceId={shown.device.id}/></ContributionProvider>, {fetch: server.fetch})

    expect((await screen.findByRole("link", {name: "Audit entries"})).getAttribute("href"))
      .toBe(`/audit?resource=devices&id=${shown.device.id}`)
  })
})
