// @vitest-environment jsdom
import {afterEach, beforeEach, describe, expect, it, vi} from "vitest"
import {act, cleanup, render, screen} from "@testing-library/react"
import {classifyError, createLabels} from "../src/index.js"
import {useNow} from "../src/react/index.js"

const NOW = Date.parse("2026-06-01T12:00:00Z")
const MINUTE = 60_000
const HOUR = 60 * MINUTE
const DAY = 24 * HOUR

describe("formatRelativeTime", () => {
  const format = (offset: number, locale = "en") => createLabels({locale}).formatRelativeTime(NOW + offset, NOW)

  it.each([
    [-5 * MINUTE, "5 minutes ago"],
    [-59 * MINUTE - 59_000, "59 minutes ago"],
    [-HOUR, "1 hour ago"],
    [-30 * HOUR, "1 day ago"],
    [-29 * DAY, "29 days ago"],
    [-60 * DAY, "1 month ago"],
    [-800 * DAY, "2 years ago"],
    [5 * MINUTE, "in 5 minutes"],
  ])("words an offset of %i ms as %s", (offset, text) => {
    expect(format(offset)).toBe(text)
  })

  it("counts the minute that began for what is to come", () => {
    expect(format(3 * DAY - 2_000)).toBe("in 3 days")
    expect(format(HOUR - 20_000)).toBe("in 1 hour")
  })

  it("reads now within a minute, on both sides", () => {
    expect([-59_000, 0, 59_000].map((offset) => format(offset))).toEqual(["now", "now", "now"])
  })

  it("speaks the locale, and takes every form of a timestamp", () => {
    expect(format(-5 * MINUTE, "de")).toBe("vor 5 Minuten")
    const labels = createLabels()
    const time = NOW - HOUR
    expect([time, new Date(time), new Date(time).toISOString()].map((value) => labels.formatRelativeTime(value, NOW)))
      .toEqual(["1 hour ago", "1 hour ago", "1 hour ago"])
  })
})

describe("useNow", () => {
  beforeEach(() => vi.useFakeTimers({now: NOW}))
  afterEach(() => {
    cleanup()
    vi.useRealTimers()
  })

  function Now({name}: { readonly name: string }) {
    return <span data-testid={name}>{useNow() - NOW}</span>
  }

  it("moves on while it is used, with one timer for all, and stops afterwards", () => {
    const view = render(<><Now name="a"/><Now name="b"/></>)
    expect(vi.getTimerCount()).toBe(1)
    act(() => void vi.advanceTimersByTime(MINUTE))
    expect([screen.getByTestId("a").textContent, screen.getByTestId("b").textContent]).toEqual(["60000", "60000"])
    view.unmount()
    expect(vi.getTimerCount()).toBe(0)
  })

  it("is current when it is first used long after the page loaded", () => {
    vi.setSystemTime(NOW + DAY)
    render(<Now name="a"/>)
    expect(screen.getByTestId("a").textContent).toBe(String(DAY))
  })
})

describe("classifyError", () => {
  it("answers a classified error with itself", () => {
    const view = classifyError(Object.assign(new Error("Gone"), {code: "invoices.gone", kind: "not_found"}))
    expect(view.kind).toBe("not_found")
    expect(classifyError(view)).toBe(view)
  })
})
