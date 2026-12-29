import {describe, expect, it} from "vitest"
import {emptyFilterForm, isEmptyFilter, toAddress, toForm, toJobFilter} from "../src/filter.js"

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
})

// Spec 0165, FR-016: a filter by trace names a time of at most 31 days.
describe("a filter by trace", () => {
  const trace = "4bf92f3577b34da6a3ce929d0e0e4736"
  const now = Date.parse("2026-06-30T12:00:00Z")
  const filter = (time: { enqueuedFrom?: string; enqueuedBefore?: string }) => toJobFilter({...emptyFilterForm, trace: ` ${trace} `, ...time}, "UTC", now)

  it("looks at the last 31 days where no time is set", () => {
    expect(filter({})).toEqual({traceId: trace, enqueuedFrom: "2026-05-30T13:00:00.000Z", enqueuedBefore: "2026-06-30T13:00:00.000Z"})
  })

  it("keeps the part of the time that is set, and the time of both", () => {
    expect(filter({enqueuedBefore: "2026-03-01T00:00"})).toEqual({
      traceId: trace, enqueuedFrom: "2026-01-29T00:00:00.000Z", enqueuedBefore: "2026-03-01T00:00:00.000Z",
    })
    expect(filter({enqueuedFrom: "2026-01-01T00:00"})).toEqual({
      traceId: trace, enqueuedFrom: "2026-01-01T00:00:00.000Z", enqueuedBefore: "2026-02-01T00:00:00.000Z",
    })
    expect(filter({enqueuedFrom: "2026-06-29T00:00"})!.enqueuedBefore).toBe("2026-06-30T13:00:00.000Z")
    expect(filter({enqueuedFrom: "2026-01-01T00:00", enqueuedBefore: "2026-01-02T00:00"})).toEqual({
      traceId: trace, enqueuedFrom: "2026-01-01T00:00:00.000Z", enqueuedBefore: "2026-01-02T00:00:00.000Z",
    })
  })

  it("comes from the page's address, of which only what can be one is taken", () => {
    const address = toAddress({trace, from: "2026-06-01T13:00:00Z", before: "nonsense", other: 1})
    expect(address).toEqual({trace, from: "2026-06-01T13:00:00.000Z"})
    expect(toForm(address, "UTC")).toEqual({...emptyFilterForm, trace, enqueuedFrom: "2026-06-01T13:00"})
    expect(toForm(toAddress({}), "UTC")).toEqual(emptyFilterForm)
  })
})
