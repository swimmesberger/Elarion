import {describe, expect, it} from "vitest"
import {emptyFilterForm, isEmptyFilter, toJobFilter, wallTimeToInstant} from "../src/filter.js"

describe("the filter of jobs.list", () => {
  it("is undefined when nothing is set, so the list asks for every job", () => {
    expect(toJobFilter(emptyFilterForm, "UTC")).toBeUndefined()
    expect(toJobFilter({...emptyFilterForm, name: "   "}, "UTC")).toBeUndefined()
    expect(isEmptyFilter(undefined)).toBe(true)
    expect(isEmptyFilter({name: null})).toBe(true)
  })

  it("carries each part that is set, text trimmed, times as UTC instants", () => {
    const filter = toJobFilter({
      ...emptyFilterForm,
      name: " invoices.sendEmail ",
      queue: "mail",
      state: "Failed",
      key: "invoice:7",
      enqueuedFrom: "2026-06-01T13:00",
      endedFrom: "2026-06-01T14:00",
      endedBefore: "2026-06-01T15:00",
    }, "UTC")
    expect(filter).toEqual({
      name: "invoices.sendEmail",
      queue: "mail",
      state: "Failed",
      key: "invoice:7",
      enqueuedFrom: "2026-06-01T13:00:00.000Z",
      endedFrom: "2026-06-01T14:00:00.000Z",
      endedBefore: "2026-06-01T15:00:00.000Z",
    })
    expect(isEmptyFilter(filter)).toBe(false)
  })

  it("reads a time as the wall time of the zone the page shows its times in, across daylight saving time", () => {
    expect(wallTimeToInstant("2026-03-02T14:00", "Europe/Vienna")).toBe("2026-03-02T13:00:00.000Z")
    expect(wallTimeToInstant("2026-07-01T14:00", "Europe/Vienna")).toBe("2026-07-01T12:00:00.000Z")
    expect(wallTimeToInstant("2026-07-01T14:00:30", "America/New_York")).toBe("2026-07-01T18:00:30.000Z")
    expect(wallTimeToInstant("2026-07-01T14:00")).toBe(new Date(2026, 6, 1, 14, 0).toISOString())
    expect(wallTimeToInstant("yesterday", "UTC")).toBeUndefined()
  })
})
