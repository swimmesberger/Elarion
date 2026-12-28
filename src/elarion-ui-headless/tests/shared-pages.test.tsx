// @vitest-environment jsdom
// What the pages of modules share (spec 0164, FR-026 to FR-030; ADR-0317): record pages, related links, the search over every
// module's provider and the section of the operator modules, on a real registry and a real router.
import {afterEach, describe, expect, it, vi} from "vitest"
import {act, cleanup, render, renderHook, screen, waitFor} from "@testing-library/react"
import type {ReactNode} from "react"
import {Outlet, RouterProvider, createMemoryHistory, createRootRoute, createRoute, createRouter} from "@tanstack/react-router"
import {contribute, createContributionRegistry, defineModule, type Contribution, type ModuleManifest} from "@swimmesberger/elarion-contributions"
import {ContributionProvider} from "@swimmesberger/elarion-contributions/react"
import {moduleMounts} from "@swimmesberger/elarion-contributions/tanstack-router"
import {isId, isTraceId} from "../src/index.js"
import {
  createShell,
  navigationTree,
  operationsSection,
  RecordLink,
  RelatedLinks,
  searchTarget,
  ShellLink,
  ShellProvider,
  shellNavigation,
  shellNavigationSections,
  shellRecordPages,
  shellRelatedLinks,
  shellSearchProviders,
  useShellSearch,
  type NavigationItem,
  type SearchContext,
  type SearchProvider,
} from "../src/react/index.js"
import {createRouterNavigation} from "../src/tanstack-router.js"
import {caps} from "./fakes.js"

afterEach(cleanup)

const TRACE = "0af7651916cd43dd8448eb211c80319c"

const jobs = defineModule({
  name: "Jobs",
  contributes: [
    contribute(shellRecordPages, [{id: "jobs.job", resource: "jobs", to: "~/$id", when: {permission: "jobs.get"}}]),
    contribute(shellRelatedLinks, [{
      id: "jobs.of-trace", label: "Jobs of this trace", to: "~/?trace=$trace&from=$from&before=$before", needs: ["trace", "from", "before"],
      order: 2,
    }]),
  ],
})
const audit = defineModule({
  name: "AuditTrail",
  contributes: [contribute(shellRelatedLinks, [
    {id: "audit.of-trace", label: "Entries of this trace", to: "~/?trace=$trace", needs: ["trace"], order: 1},
    {id: "audit.of-record", label: "Audit entries", to: "~/?resource=$resource&id=$id", needs: ["resource", "id"]},
  ])],
})

// An application that mounts both modules below /admin and shows `ui` on its start page.
function application(ui: ReactNode, options: { manifests?: ModuleManifest[]; permissions?: string[] } = {}) {
  const root = createRootRoute({component: Outlet})
  const home = createRoute({getParentRoute: () => root, path: "/", component: () => <>{ui}</>})
  const admin = createRoute({getParentRoute: () => root, path: "admin"})
  const mounted = (path: string, module: string) => {
    const top = createRoute({getParentRoute: () => admin, path, staticData: {elarion: {module}}})
    return top.addChildren([
      createRoute({getParentRoute: () => top, path: "/"}), createRoute({getParentRoute: () => top, path: "$id"}),
    ])
  }
  const router = createRouter({
    routeTree: root.addChildren([home, admin.addChildren([mounted("jobs", "Jobs"), mounted("audit", "AuditTrail")])]),
    history: createMemoryHistory({initialEntries: ["/"]}),
  })
  const capabilities = caps(options.permissions ?? ["jobs.get"])
  const registry = createContributionRegistry(options.manifests ?? [jobs, audit], capabilities, {mounts: moduleMounts(router)})
  const shell = createShell({capabilities, transport: {rpcUrl: "/rpc"}, navigation: createRouterNavigation(router)})
  render(
    <ContributionProvider registry={registry}>
      <ShellProvider value={shell}><RouterProvider router={router as never}/></ShellProvider>
    </ContributionProvider>
  )
  return {router, shell}
}

describe("a record", () => {
  it("is a link to the page that shows it, below where the application mounted the module (FR-026)", async () => {
    application(<RecordLink resource="jobs" id="a/b" className="font-mono"/>)

    const link = await screen.findByRole("link", {name: "a/b"})
    expect(link.getAttribute("href")).toBe("/admin/jobs/a%2Fb")
    expect(link.className).toBe("font-mono")
  })

  it("is text where no module has a page for it, where the person may not open it, and without modules", async () => {
    application(<p>record <RecordLink resource="invoices" id="42"/></p>)
    expect((await screen.findByText("record 42")).querySelector("a")).toBeNull()
    cleanup()

    application(<p>record <RecordLink resource="jobs" id="42">Forty-two</RecordLink></p>, {permissions: []})
    expect((await screen.findByText("record Forty-two")).querySelector("a")).toBeNull()
    cleanup()

    render(<p>record <RecordLink resource="jobs" id="42"/></p>)
    expect(screen.getByText("record 42").querySelector("a")).toBeNull()
  })
})

describe("what else exists about a record", () => {
  it("links to what each module has, in order, where what the link needs is known (FR-027)", async () => {
    application(<RelatedLinks resource="jobs" id="a b&c" traceId={TRACE} at="2026-12-28T12:00:00Z" linkClassName="underline"/>)

    const links = await screen.findAllByRole("link")
    expect(links.map((link) => [link.textContent, link.getAttribute("href")])).toEqual([
      ["Audit entries", "/admin/audit?resource=jobs&id=a+b%26c"],
      ["Entries of this trace", `/admin/audit?trace=${TRACE}`],
      ["Jobs of this trace", `/admin/jobs?trace=${TRACE}&from=2026-12-28T11%3A00%3A00.000Z&before=2026-12-29T12%3A00%3A00.000Z`],
    ].map(([text, href]) => [text, href]))
    expect(links[0].className).toContain("underline")
    expect(screen.getByRole("list", {name: "Related"})).toBeTruthy()
  })

  it("shows nothing for an id without its resource, and nothing without modules", async () => {
    application(<div data-testid="page"><RelatedLinks id="42" traceId={null}/></div>)
    expect((await screen.findByTestId("page")).textContent).toBe("")
    cleanup()

    render(<div data-testid="page"><RelatedLinks resource="jobs" id="42"/></div>)
    expect(screen.getByTestId("page").textContent).toBe("")
  })

  it.each(["42", "123456789012345678901234567890", "true", "1e5", '{"a":1}'])("keeps the id %s the text it is on the page it leads to", async (id) => {
    const {router} = application(<RelatedLinks resource="orders" id={id}/>)

    const link = await screen.findByRole("link")
    act(() => link.click())

    await waitFor(() => expect(router.state.location.pathname).toBe("/admin/audit"))
    expect(router.state.location.search).toEqual({resource: "orders", id})
  }, 10_000)
})

describe("the application's search", () => {
  const provider = (search: SearchProvider["search"], label = "Jobs"): ModuleManifest =>
    defineModule({name: label, contributes: [contribute(shellSearchProviders, [{id: label, label, search}])]})

  function searching(manifests: ModuleManifest[], permissions: string[] = []) {
    const capabilities = caps(permissions)
    const registry = createContributionRegistry(manifests, capabilities)
    const shell = createShell({capabilities, transport: {rpcUrl: "/rpc"}})
    return renderHook(({text}) => useShellSearch(text, {delayMs: 5}), {
      initialProps: {text: ""},
      wrapper: ({children}) => (
        <ContributionProvider registry={registry}><ShellProvider value={shell}>{children}</ShellProvider></ContributionProvider>
      ),
    })
  }

  it("asks each provider once typing pauses, with the transport and what the person may do (FR-028)", async () => {
    const contexts: SearchContext[] = []
    const search = vi.fn(async (text: string, context: SearchContext) => {
      contexts.push(context)
      return [{id: text, title: text, to: "~/$id", module: "Jobs", params: {id: text}}]
    })
    const {result, rerender} = searching([provider(search), provider(async () => [], "Nothing")], ["jobs.get"])
    expect(result.current).toEqual({groups: [], isSearching: false})

    rerender({text: "ab"})
    rerender({text: " abc "})
    expect(result.current.isSearching).toBe(true)
    await waitFor(() => expect(result.current.isSearching).toBe(false))

    expect(search.mock.calls.map(([text]) => text)).toEqual(["abc"])
    expect(contexts[0].transport.rpcUrl).toBe("/rpc")
    expect(contexts[0].labels.t("elarion.nav.operations")).toBe("Operations")
    expect([contexts[0].can("jobs.get"), contexts[0].can("jobs.list")]).toEqual([true, false])
    expect(result.current.groups).toHaveLength(1)
    expect(searchTarget(result.current.groups[0].hits[0])).toEqual({to: "~/$id", module: "Jobs", params: {id: "abc"}})

    rerender({text: ""})
    expect(result.current.groups).toEqual([])
    expect(contexts[0].signal.aborted).toBe(true)
  })

  it("keeps the hits of the others when a provider fails, also when it throws at once", async () => {
    const {result, rerender} = searching([
      provider(() => { throw new Error("broken") }, "Broken"), provider(async () => [{id: "1", title: "One", to: "/one"}], "Works"),
    ])
    rerender({text: "one"})

    await waitFor(() => expect(result.current).toMatchObject({isSearching: false, groups: [{id: "Broken"}, {id: "Works"}]}))
    expect((result.current.groups[0].error as Error).message).toBe("broken")
    expect(result.current.groups[1].hits).toHaveLength(1)
  })

  it("drops the answer to a text the person typed over", async () => {
    let answerFirst = (_: { id: string; title: string; to: string }[]) => {}
    const {result, rerender} = searching([provider((text) => text === "first"
      ? new Promise((resolve) => { answerFirst = resolve })
      : Promise.resolve([{id: text, title: text, to: "/"}]))])
    rerender({text: "first"})
    await act(() => new Promise((resolve) => setTimeout(resolve, 20)))
    rerender({text: "second"})
    await waitFor(() => expect(result.current.groups[0]?.hits[0].title).toBe("second"))

    await act(async () => answerFirst([{id: "first", title: "first", to: "/"}]))

    expect(result.current.groups[0].hits[0].title).toBe("second")
  })

  it("leads to a page of the module, wherever it is mounted", async () => {
    application(<ShellLink {...searchTarget({id: "1", title: "One", to: "~/$id", module: "Jobs", params: {id: "1"}})}>One</ShellLink>)
    expect((await screen.findByRole("link")).getAttribute("href")).toBe("/admin/jobs/1")
  })

  it("tells an id and a trace id from any other text (FR-029)", () => {
    expect(["0190f3a2-0000-7000-8000-000000000001", "0190F3A2-0000-7000-8000-00000000000A"].every(isId)).toBe(true)
    expect(["", "invoice", "0190f3a2", TRACE, " 0190f3a2-0000-7000-8000-000000000001"].some(isId)).toBe(false)
    expect(isTraceId(TRACE)).toBe(true)
    expect(["0".repeat(32), TRACE.slice(1), `${TRACE}0`, "0190f3a2-0000-7000-8000-000000000001"].some(isTraceId)).toBe(false)
  })
})

describe("the section of the operator modules (FR-030)", () => {
  const item: Contribution<NavigationItem> = {id: "jobs.jobs", label: "Jobs", to: "/jobs", section: operationsSection.id, order: 90}
  const home: Contribution<NavigationItem> = {id: "home", label: "Home", to: "/"}

  it("holds their items where the application contributed it, under the name it gave", () => {
    const registry = createContributionRegistry([
      defineModule({name: "Shell", contributes: [
        contribute(shellNavigationSections, [{...operationsSection, label: "Betrieb"}, {id: "empty", label: "Empty"}]),
        contribute(shellNavigation, [home, item]),
      ]}),
    ], caps())
    const tree = navigationTree(registry.get(shellNavigation), registry.get(shellNavigationSections))

    expect(tree.top.map(({id}) => id)).toEqual(["home"])
    expect(tree.groups.map(({section, items}) => [section.label, items.map(({id}) => id)])).toEqual([["Betrieb", ["jobs.jobs"]]])
  })

  it("loses no item where it did not", () => {
    expect(navigationTree([home, item], []).top).toEqual([home, item])
  })
})
