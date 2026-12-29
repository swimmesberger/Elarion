// The filter in the page's address, and what the operations are asked with.
import {describe, expect, it} from "vitest"
import {fromForm, pathTo, toAddress, toFilter, toForm} from "../src/address.js"

const NOW = Date.parse("2026-06-15T12:00:00Z")
const TRACE = "4bf92f3577b34da6a3ce929d0e0e4736"

describe("the address of the runs", () => {
  it("keeps what can be a filter, whatever a person typed", () => {
    expect(toAddress({workflow: " orders.fulfil ", key: 2026, state: "Stalled", from: "2026-06-01T14:00:00Z", before: "soon", other: "x", trace: ""})).toEqual({
      workflow: "orders.fulfil", key: "2026", state: "Stalled", from: "2026-06-01T14:00:00.000Z",
    })
    expect(toAddress({state: "Broken", key: {a: 1}})).toEqual({})
  })

  it("is read back from the path that a link has", () => {
    const address = {workflow: "orders.fulfil", state: "InTrouble", key: "a&b=c"} as const
    const search = Object.fromEntries(new URLSearchParams(pathTo(address).slice("~/runs?".length)))
    expect(toAddress(search)).toEqual(address)
    expect(pathTo({})).toBe("~/runs")
  })

  it("is the filter of the operations: none for every run, and in trouble as a part of its own", () => {
    expect(toFilter({})).toBeUndefined()
    expect(toFilter({state: "InTrouble"})).toEqual({inTrouble: true})
    expect(toFilter({workflow: "orders.fulfil", state: "Failed", endedFrom: "2026-06-01T14:00:00.000Z"})).toEqual({
      workflow: "orders.fulfil", state: "Failed", endedFrom: "2026-06-01T14:00:00.000Z",
    })
  })

  it("names a time with a trace, which the operation needs", () => {
    expect(toFilter({trace: TRACE.toUpperCase()}, NOW)).toEqual({
      traceId: TRACE, startedFrom: "2026-05-15T13:00:00.000Z", startedBefore: "2026-06-15T13:00:00.000Z",
    })
    expect(toFilter({trace: TRACE, from: "2026-06-01T00:00:00.000Z", before: "2026-06-02T00:00:00.000Z"}, NOW)).toEqual({
      traceId: TRACE, startedFrom: "2026-06-01T00:00:00.000Z", startedBefore: "2026-06-02T00:00:00.000Z",
    })
  })

  it("shows its times in the form as the page's time zone has them", () => {
    const form = toForm({key: "7", from: "2026-06-01T14:00:00.000Z"}, "Europe/Vienna")
    expect([form.key, form.from, form.state]).toEqual(["7", "2026-06-01T16:00", ""])
    expect(fromForm(form, "Europe/Vienna")).toEqual({key: "7", from: "2026-06-01T14:00:00.000Z"})
  })
})
