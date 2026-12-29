import {describe, expect, it} from "vitest"
import {render, screen} from "@testing-library/react"
import {contribute, createContributionRegistry} from "@swimmesberger/elarion-contributions"
import {ContributionProvider} from "@swimmesberger/elarion-contributions/react"
import {createShell, shellRelatedLinks, ShellProvider} from "@swimmesberger/elarion-ui-headless/react"
import {RelatedLinks} from "../src/index.js"

// Spec 0164, FR-027.
describe("RelatedLinks", () => {
  it("shows what modules contributed about the record, with the classes a page adds", () => {
    const capabilities = {
      user: {isAuthenticated: true},
      isModuleEnabled: () => true, hasPermission: () => true, hasRole: () => false, isFlagEnabled: () => true,
    }
    const registry = createContributionRegistry([{name: "Audit", contributes: [
      contribute(shellRelatedLinks, [
        {id: "audit.of-record", label: "Audit entries", to: "/audit?resource=$resource&id=$id", needs: ["resource", "id"]},
        {id: "audit.of-trace", label: "Entries of this trace", to: "/audit?trace=$trace", needs: ["trace"]},
      ]),
    ]}], capabilities)
    render(
      <ContributionProvider registry={registry}>
        <ShellProvider value={createShell({capabilities, transport: {rpcUrl: "/rpc"}})}>
          <RelatedLinks resource="invoices" id="7" className="mt-4" linkClassName="font-medium"/>
        </ShellProvider>
      </ContributionProvider>
    )

    const link = screen.getByRole("link", {name: "Audit entries"})
    expect(link.getAttribute("href")).toBe("/audit?resource=invoices&id=7")
    expect(link.className).toContain("font-medium")
    expect(screen.getAllByRole("listitem")).toHaveLength(1)
    expect(screen.getByRole("list").className).toContain("mt-4")
  })
})
