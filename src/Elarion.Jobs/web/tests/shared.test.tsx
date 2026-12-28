// What the module gives to the pages of others and to the application's search (ADR-0317; spec 0164, FR-026 to FR-030), as an
// application composes it: the package's own manifest in a registry that knows where the module is mounted.
import {describe, expect, it} from "vitest"
import {screen} from "@testing-library/react"
import {userEvent} from "@testing-library/user-event"
import {contribute, createContributionRegistry} from "@swimmesberger/elarion-contributions"
import {ContributionProvider} from "@swimmesberger/elarion-contributions/react"
import {createLabels} from "@swimmesberger/elarion-ui-headless"
import {operationsSection, shellNavigation, shellRecordPages, shellRelatedLinks, shellSearchProviders} from "@swimmesberger/elarion-ui-headless/react"
import {manifest} from "../src/index.js"
import {JobPage} from "../src/JobPage.js"
import {JobsPage} from "../src/JobsPage.js"
import {fakeServer, job, page, problem, READ, renderPage} from "./harness.js"

function composed(permissions: readonly string[] = READ) {
  return createContributionRegistry([manifest], {
    isModuleEnabled: () => true,
    hasPermission: (permission: string) => permissions.includes(permission),
    hasRole: () => false,
    isFlagEnabled: () => true,
  }, {mounts: {Jobs: "/admin/jobs"}})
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

describe("what the Jobs module shares", () => {
  it("puts its item into the section of the operator modules, and names its record pages", () => {
    const registry = composed()

    expect(registry.get(shellNavigation).map(({to, section}) => [to, section])).toEqual([["/admin/jobs", operationsSection.id]])
    expect(Object.fromEntries(registry.get(shellRecordPages).map(({resource, to}) => [resource, to]))).toEqual({
      "jobs": "/admin/jobs/$id", "jobs.queues": "/admin/jobs/queues", "jobs.schedules": "/admin/jobs/schedules",
    })
    expect(composed(["jobs.list"]).get(shellRecordPages)).toEqual([])
    expect(composed(["jobs.list"]).get(shellSearchProviders)).toEqual([])
  })

  it("finds a job by its id, and nothing by the id of something else", async () => {
    const found = job({key: "invoice:7"})
    const server = fakeServer({
      "jobs.get": ({id}) => id === found.id ? {job: found, command: {}, savedState: null} : problem(404, "jobs.not_found", "No job"),
    })

    expect(await search(found.id, server.fetch)).toEqual([{
      id: found.id, title: "invoices.sendEmail", description: "invoice:7", to: "~/$jobId", module: "Jobs", params: {jobId: found.id},
    }])
    expect(await search("0190f3a2-0000-7000-8000-ffffffffffff", server.fetch)).toEqual([])
  })

  it("finds the jobs of a trace, in the longest time the list takes", async () => {
    const server = fakeServer({"jobs.list": () => page([job(), job()])})
    const trace = "4bf92f3577b34da6a3ce929d0e0e4736"

    expect(await search(trace, server.fetch)).toHaveLength(2)
    const {filter, size} = server.of("jobs.list")[0]!.params as { filter: Record<string, string>; size: number }
    expect([filter.traceId, size]).toEqual([trace, 5])
    expect(Date.parse(filter.enqueuedBefore!) - Date.parse(filter.enqueuedFrom!)).toBe(31 * 86_400_000)
    expect(await search(trace, server.fetch, ["jobs.get"])).toEqual([])
  })

  it("leads from a record with a trace to the jobs of the trace, which the list opens with", async () => {
    const trace = "4bf92f3577b34da6a3ce929d0e0e4736"
    const server = fakeServer({"jobs.list": () => page([job()])})
    const link = composed().get(shellRelatedLinks)[0]!

    expect([link.to, link.needs]).toEqual(["/admin/jobs?trace=$trace&from=$from&before=$before", ["trace", "from", "before"]])
    expect(composed(["jobs.get"]).get(shellRelatedLinks)).toEqual([])
    renderPage(<JobsPage address={{trace, from: "2026-06-01T13:00:00.000Z", before: "2026-06-02T14:00:00.000Z"}}/>, {fetch: server.fetch})
    await screen.findByRole("table", {name: "Jobs"})
    expect(server.of("jobs.list")[0]!.params.filter).toEqual({
      traceId: trace, enqueuedFrom: "2026-06-01T13:00:00.000Z", enqueuedBefore: "2026-06-02T14:00:00.000Z",
    })
    expect((screen.getByLabelText("Trace id") as HTMLInputElement).value).toBe(trace)
    expect((screen.getByLabelText("Enqueued from") as HTMLInputElement).value).toBe("2026-06-01T13:00")
  })

  it("finds the jobs of an exact key, where the person may list them", async () => {
    const server = fakeServer({"jobs.list": () => page([job({key: "invoice:7"}), job({key: "invoice:7"})])})

    expect(await search("invoice:7", server.fetch)).toHaveLength(2)
    expect(server.of("jobs.list")[0]!.params).toEqual({filter: {key: "invoice:7"}, size: 5})
    expect(await search("invoice:7", server.fetch, ["jobs.get"])).toEqual([])
    expect(server.calls).toHaveLength(1)
  })

  it("does not ask the server for a text that is neither", async () => {
    const server = fakeServer({})
    for (const text of ["invoice", "send an e-mail: now", "0190f3a2", ":", "0".repeat(32)]) {
      expect(await search(text, server.fetch)).toEqual([])
    }
    expect(server.calls).toEqual([])
  })

  it("throws what is no missing job, for the search to show", async () => {
    const server = fakeServer({"jobs.get": () => problem(500, "internal", "broken")})
    await expect(search(job().id, server.fetch)).rejects.toThrow("broken")
  })
})

// Another module and the application, as their manifests say it.
const others = createContributionRegistry([{name: "Others", contributes: [
  contribute(shellRecordPages, [{id: "run", resource: "workflows.runs", to: "/workflows/runs/$id"}]),
  contribute(shellRelatedLinks, [{id: "audit", label: "Audit entries", to: "/audit?resource=$resource&id=$id", needs: ["resource", "id"]}]),
]}], {isModuleEnabled: () => true, hasPermission: () => true, hasRole: () => false, isFlagEnabled: () => true})

describe("a job's page", () => {
  it("links to what other modules have about the job", async () => {
    const shown = job()
    const server = fakeServer({"jobs.get": () => ({job: shown, command: {}, savedState: null})})
    renderPage(<ContributionProvider registry={others}><JobPage jobId={shown.id}/></ContributionProvider>, {fetch: server.fetch})

    expect((await screen.findByRole("link", {name: "Audit entries"})).getAttribute("href")).toBe(`/audit?resource=jobs&id=${shown.id}`)
  })

  it("leads from the job of a step to its run, which is what is repaired once it has the answer", async () => {
    const run = "0190f3a2-0000-7000-8000-00000000abcd"
    const shown = job({parent: {resource: "workflows.runs", id: run}, traceId: "4bf92f3577b34da6a3ce929d0e0e4736"})
    const server = fakeServer({
      "jobs.get": () => ({job: shown, command: {}, savedState: null}),
      "jobs.retry": () => ({outcome: "RecordedByParent", parent: shown.parent}),
    })
    renderPage(<ContributionProvider registry={others}><JobPage jobId={shown.id}/></ContributionProvider>, {fetch: server.fetch})

    expect((await screen.findByRole("link", {name: run})).getAttribute("href")).toBe(`/workflows/runs/${run}`)
    expect(screen.getByText(shown.traceId!)).toBeTruthy()
    await userEvent.click(screen.getByRole("button", {name: "Retry"}))
    expect((await screen.findByText(/^Not retried: the workflow run has recorded/)).textContent).toContain("Let the run go on instead.")
  })
})
