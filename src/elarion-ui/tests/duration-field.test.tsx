import {describe, expect, it} from "vitest"
import {render, screen, waitFor} from "@testing-library/react"
import {userEvent} from "@testing-library/user-event"
import {DurationField} from "../src/index.js"
import {BookingForm, fieldClient, fieldProviders, valuesOf} from "./fields-harness.js"
import {violations} from "./harness.js"

function renderDuration(options: { locale?: string; name?: "minutes" | "span"; bare?: "hours" | "minutes"; min?: number; max?: number; initial?: number } = {}) {
  const {client, calls} = fieldClient()
  const {wrapper} = fieldProviders(options.locale ?? "en")
  const view = render(
    <BookingForm client={client} initialValues={options.initial === undefined ? {} : {minutes: options.initial}}>
      {() => <DurationField name={options.name ?? "minutes"} label="Duration" bare={options.bare} min={options.min} max={options.max}/>}
    </BookingForm>,
    {wrapper}
  )
  return {...view, calls, values: () => valuesOf(screen.getByTestId("values")), input: () => screen.getByRole("textbox", {name: /Duration/}) as HTMLInputElement}
}

describe("A duration field reads what people write", () => {
  it.each(["1:30", "1.5", "1.5h", "90m", "1h 30m"])("reads %s as 90 minutes and shows 1:30", async (text) => {
    const {input, values} = renderDuration()
    await userEvent.type(input(), text)
    await userEvent.tab()
    expect(values().minutes).toBe(90)
    expect(input().value).toBe("1:30")
  })

  it("reads a decimal comma under a locale that writes one", async () => {
    const {input, values} = renderDuration({locale: "de"})
    await userEvent.type(input(), "1,5")
    await userEvent.tab()
    expect(values().minutes).toBe(90)
  })

  it("reads a bare number as minutes when asked to", async () => {
    const {input, values} = renderDuration({bare: "minutes"})
    await userEvent.type(input(), "45")
    await userEvent.tab()
    expect(values().minutes).toBe(45)
    expect(input().value).toBe("0:45")
  })

  it("writes TimeSpan text to a TimeSpan member", async () => {
    const {input, values} = renderDuration({name: "span"})
    await userEvent.type(input(), "1:30")
    await userEvent.tab()
    expect(values().span).toBe("01:30:00")
  })

  it("shows an initial value as h:mm", () => {
    const {input} = renderDuration({initial: 135})
    expect(input().value).toBe("2:15")
  })

  it.each([
    ["abc", {}, "Enter a duration like 1:30 or 1.5 h."],
    ["-1:00", {}, "Enter at least 0:00."],
    ["9:00", {max: 480}, "Enter at most 8:00."],
  ])("refuses %s with a message", async (text, limits, message) => {
    const {input, values, calls} = renderDuration(limits)
    await userEvent.type(input(), text)
    await userEvent.tab()
    expect(await screen.findByText(message)).toBeTruthy()
    expect(values().minutes).toBeUndefined()
    await userEvent.click(screen.getByRole("button", {name: "Book"}))
    expect(calls.filter((call) => call.method === "bookings.create")).toHaveLength(0)
  })

  it("takes a negative duration when min allows it", async () => {
    const {input, values} = renderDuration({min: -600})
    await userEvent.type(input(), "-1:00")
    await userEvent.tab()
    expect(values().minutes).toBe(-60)
  })

  it("sends the typed duration when the person presses Enter", async () => {
    const {input, calls} = renderDuration()
    await userEvent.type(input(), "2h{Enter}")
    await waitFor(() => expect(calls.find((call) => call.method === "bookings.create")?.params).toMatchObject({minutes: 120}))
  })

  it("has no accessibility violations, valid and refused", async () => {
    const {container, input} = renderDuration()
    expect(await violations(container)).toEqual([])
    await userEvent.type(input(), "abc")
    await userEvent.tab()
    await screen.findByText("Enter a duration like 1:30 or 1.5 h.")
    expect(await violations(container)).toEqual([])
  })
})
