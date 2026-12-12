import {afterEach, describe, expect, it, vi} from "vitest"
import {render, screen, waitFor, within} from "@testing-library/react"
import {userEvent} from "@testing-library/user-event"
import {DateField} from "../src/index.js"
import {BookingForm, fieldClient, fieldProviders, valuesOf, viewport} from "./fields-harness.js"
import {violations} from "./harness.js"

afterEach(() => vi.unstubAllGlobals())

function renderDate(options: { locale?: string; initial?: string; min?: string; max?: string } = {}) {
  const {client, calls} = fieldClient()
  const {wrapper} = fieldProviders(options.locale ?? "de")
  const view = render(
    <BookingForm client={client} initialValues={options.initial === undefined ? {} : {day: options.initial}}>
      {() => <DateField name="day" label="Day" min={options.min} max={options.max}/>}
    </BookingForm>,
    {wrapper}
  )
  return {...view, calls, values: () => valuesOf(screen.getByTestId("values")), input: () => screen.getByRole("textbox", {name: /Day/}) as HTMLInputElement}
}

describe("A date field reads the shell's locale", () => {
  it("shows the value in the locale's numeric form", () => {
    const {input} = renderDate({initial: "2026-12-31"})
    expect(input().value).toBe("31.12.2026")
  })

  it("reads a date typed in the locale's order when the person leaves the field", async () => {
    const {input, values} = renderDate()
    await userEvent.type(input(), "31.12.2026")
    await userEvent.tab()
    expect(values().day).toBe("2026-12-31")
    expect(input().value).toBe("31.12.2026")
  })

  it("reads a date in the order of an en-US shell", async () => {
    const {input, values} = renderDate({locale: "en-US"})
    await userEvent.type(input(), "12/31/2026")
    await userEvent.tab()
    expect(values().day).toBe("2026-12-31")
  })

  it("refuses a date that does not exist, keeps no value and sends nothing", async () => {
    const {input, values, calls} = renderDate()
    await userEvent.type(input(), "31.02.2026")
    await userEvent.tab()
    expect(await screen.findByText("Enter a date like 31.12.2026.")).toBeTruthy()
    expect(input().getAttribute("aria-invalid")).toBe("true")
    expect(values().day).toBeUndefined()
    await userEvent.click(screen.getByRole("button", {name: "Book"}))
    expect(calls.filter((call) => call.method === "bookings.create")).toHaveLength(0)
  })

  it("sends the typed date when the person presses Enter", async () => {
    const {input, calls} = renderDate()
    await userEvent.type(input(), "24.12.2026{Enter}")
    await waitFor(() => expect(calls.find((call) => call.method === "bookings.create")?.params).toMatchObject({day: "2026-12-24"}))
  })

  it("opens a calendar on the value's month with weeks from the locale's first day, and picks a day", async () => {
    const {input, values} = renderDate({initial: "2026-12-15"})
    await userEvent.click(screen.getByRole("button", {name: "Pick a date"}))
    const grid = await screen.findByRole("grid", {name: "Dezember 2026"})
    expect(within(grid).getAllByRole("columnheader")[0]!.getAttribute("abbr")).toBe("Montag")
    expect(document.activeElement?.getAttribute("data-date")).toBe("2026-12-15")
    await userEvent.click(within(grid).getByRole("button", {name: /, 24\. Dezember 2026/}))
    await waitFor(() => expect(screen.queryByRole("grid")).toBeNull())
    expect(values().day).toBe("2026-12-24")
    expect(input().value).toBe("24.12.2026")
  })

  it("opens on today's month when there is no value", async () => {
    vi.useFakeTimers({toFake: ["Date"]})
    vi.setSystemTime(new Date(2026, 5, 10))
    try {
      renderDate({locale: "en-US"})
      await userEvent.click(screen.getByRole("button", {name: "Pick a date"}))
      const grid = await screen.findByRole("grid", {name: "June 2026"})
      expect(within(grid).getAllByRole("columnheader")[0]!.getAttribute("abbr")).toBe("Sunday")
    } finally {
      vi.useRealTimers()
    }
  })

  it("moves by day, week, month and to the week's ends from the keyboard, and Enter picks", async () => {
    const {values} = renderDate({initial: "2026-12-16"})
    await userEvent.click(screen.getByRole("button", {name: "Pick a date"}))
    await screen.findByRole("grid")
    const focused = () => document.activeElement?.getAttribute("data-date")
    await userEvent.keyboard("{ArrowRight}")
    expect(focused()).toBe("2026-12-17")
    await userEvent.keyboard("{ArrowDown}")
    expect(focused()).toBe("2026-12-24")
    await userEvent.keyboard("{ArrowUp}{ArrowLeft}")
    expect(focused()).toBe("2026-12-16")
    await userEvent.keyboard("{Home}")
    expect(focused()).toBe("2026-12-14")
    await userEvent.keyboard("{End}")
    expect(focused()).toBe("2026-12-20")
    await userEvent.keyboard("{PageDown}")
    expect(focused()).toBe("2027-01-20")
    expect(screen.getByRole("grid", {name: "Januar 2027"})).toBeTruthy()
    await userEvent.keyboard("{PageUp}{Enter}")
    await waitFor(() => expect(values().day).toBe("2026-12-20"))
  })

  it("keeps days outside min and max from being picked, and refuses a typed one", async () => {
    const {input} = renderDate({initial: "2026-12-15", min: "2026-12-10", max: "2026-12-20"})
    await userEvent.click(screen.getByRole("button", {name: "Pick a date"}))
    const grid = await screen.findByRole("grid")
    expect((within(grid).getByRole("button", {name: /, 9\. Dezember 2026/}) as HTMLButtonElement).disabled).toBe(true)
    expect((within(grid).getByRole("button", {name: /, 21\. Dezember 2026/}) as HTMLButtonElement).disabled).toBe(true)
    await userEvent.keyboard("{Escape}")
    await userEvent.clear(input())
    await userEvent.type(input(), "21.12.2026")
    await userEvent.tab()
    expect(await screen.findByText(/^Pick .*20.*or earlier\.$/)).toBeTruthy()
  })

  it("has no accessibility violations, closed and with the calendar open", async () => {
    const {container} = renderDate({initial: "2026-12-15"})
    expect(await violations(container)).toEqual([])
    await userEvent.click(screen.getByRole("button", {name: "Pick a date"}))
    await screen.findByRole("grid")
    expect(await violations(document.querySelector("[data-surface]")!)).toEqual([])
  })
})

describe("Pickers fit a phone", () => {
  it("opens the calendar in a bottom sheet on a phone", async () => {
    viewport("phone")
    renderDate({initial: "2026-12-15"})
    await userEvent.click(screen.getByRole("button", {name: "Pick a date"}))
    await screen.findByRole("grid")
    expect(document.querySelector('[data-surface="sheet"]')?.getAttribute("data-side")).toBe("bottom")
    await userEvent.keyboard("{Escape}")
    await waitFor(() => expect(screen.queryByRole("grid")).toBeNull())
    expect(document.activeElement).toBe(screen.getByRole("button", {name: "Pick a date"}))
  })
})
