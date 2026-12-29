import {afterEach, describe, expect, it, vi} from "vitest"
import {render, screen, waitFor, within} from "@testing-library/react"
import {userEvent} from "@testing-library/user-event"
import {useList} from "@swimmesberger/elarion-ui-headless/react"
import {ComboboxField} from "../src/index.js"
import {BookingForm, CLIENTS, fieldClient, fieldProviders, valuesOf, viewport, type Client} from "./fields-harness.js"
import {violations} from "./harness.js"

afterEach(() => vi.unstubAllGlobals())

const toOption = (client: Client) => ({value: client.id, label: client.name})

function ClientPicker({client, selected, required}: {
  readonly client: ReturnType<typeof fieldClient>["client"]
  readonly selected?: { value: string; label: string }
  readonly required?: boolean
}) {
  const list = useList(client, "clients.list")
  return <ComboboxField name="clientId" label={required === true ? "Client" : "Client"} list={list} search="query" option={toOption} selected={selected} delayMs={0}/>
}

function renderPicker(options: { initial?: string; selected?: { value: string; label: string }; list?: (params: Record<string, unknown>) => Promise<unknown> } = {}) {
  const {client, calls} = fieldClient(options.list === undefined ? {} : {list: options.list})
  const {wrapper} = fieldProviders()
  const view = render(
    <BookingForm client={client} initialValues={options.initial === undefined ? {} : {clientId: options.initial}}>
      {() => <ClientPicker client={client} selected={options.selected}/>}
    </BookingForm>,
    {wrapper}
  )
  return {...view, calls, values: () => valuesOf(screen.getByTestId("values"))}
}

describe("A combobox finds a record among many", () => {
  it("searches the list method once typing pauses and shows the matches", async () => {
    const {calls} = renderPicker()
    await userEvent.click(screen.getByRole("button", {name: /Client/}))
    await userEvent.type(screen.getByRole("combobox", {name: "Search…"}), "ac")
    await waitFor(() => expect(calls.at(-1)).toMatchObject({method: "clients.list", params: {query: "ac"}}))
    const listbox = screen.getByRole("listbox")
    await waitFor(() => expect(within(listbox).getAllByRole("option").map((option) => option.textContent)).toEqual(["Acme Corporation", "Acorn Bakery"]))
  })

  it("picks the highlighted option from the keyboard and shows its label", async () => {
    const {values} = renderPicker()
    await userEvent.click(screen.getByRole("button", {name: /Client/}))
    const input = screen.getByRole("combobox", {name: "Search…"})
    await waitFor(() => expect(screen.getAllByRole("option")).toHaveLength(3))
    await userEvent.keyboard("{ArrowDown}")
    expect(input.getAttribute("aria-activedescendant")).toBe(screen.getAllByRole("option")[1]!.id)
    await userEvent.keyboard("{Enter}")
    await waitFor(() => expect(screen.queryByRole("listbox")).toBeNull())
    expect(values().clientId).toBe("c2")
    expect(screen.getByRole("button", {name: /Client/}).textContent).toContain("Acorn Bakery")
  })

  it("says that more match than the first page holds", async () => {
    renderPicker({list: async () => ({items: CLIENTS.slice(0, 2), total: 40, hasNext: true, hasPrevious: false})})
    await userEvent.click(screen.getByRole("button", {name: /Client/}))
    expect(await screen.findByText("More match. Keep typing to narrow them.")).toBeTruthy()
  })

  // Spec 0166, FR-036.
  it("says that the options only resemble the text when the page holds similar hits", async () => {
    renderPicker({list: async (params) => ({
      items: CLIENTS.slice(0, 1), total: 1, hasNext: false, hasPrevious: false, similar: params.query !== undefined,
    })})
    await userEvent.click(screen.getByRole("button", {name: /Client/}))
    await waitFor(() => expect(screen.getAllByRole("option")).toHaveLength(1))
    expect(screen.queryByText(/Similar/)).toBeNull()
    await userEvent.type(screen.getByRole("combobox", {name: "Search…"}), "acne")
    expect(await screen.findByText("Nothing found for “acne”. Similar:")).toBeTruthy()
    expect(screen.getAllByRole("option")).toHaveLength(1)
  })

  it("shows the empty text when nothing matches", async () => {
    renderPicker()
    await userEvent.click(screen.getByRole("button", {name: /Client/}))
    await userEvent.type(screen.getByRole("combobox", {name: "Search…"}), "nothing")
    expect(await screen.findByText("No matches.")).toBeTruthy()
  })

  it("shows a failed search by its kind, with a retry", async () => {
    renderPicker({
      list: async () => {
        throw Object.assign(new Error("down"), {status: 503, kind: "unavailable", code: "unavailable"})
      },
    })
    await userEvent.click(screen.getByRole("button", {name: /Client/}))
    expect(await screen.findByText("Back soon")).toBeTruthy()
    expect(screen.getByRole("button", {name: "Try again"})).toBeTruthy()
  })

  it("shows the label of an initial value that is not among the loaded options", async () => {
    renderPicker({initial: "c99", selected: {value: "c99", label: "Archived Client"}})
    expect(screen.getByRole("button", {name: /Client/}).textContent).toContain("Archived Client")
  })

  it("clears an optional member", async () => {
    const {values} = renderPicker({initial: "c1"})
    await waitFor(() => expect(screen.getByRole("button", {name: /Client/}).textContent).toContain("Acme Corporation"))
    await userEvent.click(screen.getByRole("button", {name: "Clear"}))
    expect(values().clientId).toBeUndefined()
  })

  it("closes on Escape without changing the value", async () => {
    const {values} = renderPicker({initial: "c1"})
    await userEvent.click(screen.getByRole("button", {name: /Client/}))
    await waitFor(() => expect(screen.getAllByRole("option")).toHaveLength(3))
    await userEvent.keyboard("{ArrowDown}{Escape}")
    await waitFor(() => expect(screen.queryByRole("listbox")).toBeNull())
    expect(values().clientId).toBe("c1")
    expect(document.activeElement).toBe(screen.getByRole("button", {name: /Client/}))
  })

  it("has no accessibility violations while open", async () => {
    const {container} = renderPicker()
    await userEvent.click(screen.getByRole("button", {name: /Client/}))
    await waitFor(() => expect(screen.getAllByRole("option")).toHaveLength(3))
    expect(await violations(container)).toEqual([])
    expect(await violations(document.querySelector("[data-surface]")!)).toEqual([])
  })
})

describe("A combobox over fixed options", () => {
  it("filters the options by label, ignoring case and accents, without a request", async () => {
    const {client, calls} = fieldClient()
    const {wrapper} = fieldProviders()
    render(
      <BookingForm client={client}>
        {() => <ComboboxField name="clientId" label="Client" options={[{value: "a", label: "Café Müller"}, {value: "b", label: "Bistro"}]}/>}
      </BookingForm>,
      {wrapper}
    )
    await userEvent.click(screen.getByRole("button", {name: /Client/}))
    await userEvent.type(screen.getByRole("combobox", {name: "Search…"}), "CAFE MUL")
    expect(screen.getAllByRole("option").map((option) => option.textContent)).toEqual(["Café Müller"])
    expect(calls).toHaveLength(0)
  })
})

describe("Pickers fit a phone", () => {
  it("opens the options in a bottom sheet below the sm breakpoint and in a popover above it", async () => {
    viewport("phone")
    const first = renderPicker()
    await userEvent.click(screen.getByRole("button", {name: /Client/}))
    expect(document.querySelector('[data-surface="sheet"]')?.getAttribute("data-side")).toBe("bottom")
    await userEvent.keyboard("{Escape}")
    await waitFor(() => expect(document.querySelector('[data-surface="sheet"]')).toBeNull())
    expect(document.activeElement).toBe(screen.getByRole("button", {name: /Client/}))
    first.unmount()

    viewport("desktop")
    renderPicker()
    await userEvent.click(screen.getByRole("button", {name: /Client/}))
    expect(document.querySelector('[data-surface="popover"]')).not.toBeNull()
  })
})
