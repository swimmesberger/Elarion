import {describe, expect, it} from "vitest"
import {fromForm, pathTo, timeOf, toAddress, toFilter, toForm} from "../src/address.js"

// Spec 0164, FR-032.
describe("the filter in the address", () => {
  it("is what a person or a router wrote, and nothing that cannot be a part", () => {
    expect(toAddress({resource: " orders ", id: 42, user: "", outcome: "Denied", from: "2026-06-01", before: "soon", trace: null, page: 3, reads: true}))
      .toEqual({resource: "orders", id: "42", outcome: "Denied", from: "2026-06-01T00:00:00.000Z", reads: true})
    expect(toAddress({outcome: "denied", reads: "yes", from: "", id: {a: 1}})).toEqual({})
  })

  it("asks for the last thirty days of everything when it says nothing", () => {
    expect(toFilter({})).toBeUndefined()
    expect(toFilter({resource: "orders", id: "42", user: "u-1", trace: "t", action: "orders.", reads: true}))
      .toEqual({resource: "orders", resourceId: "42", userId: "u-1", traceId: "t", action: "orders.", includeReads: true})
  })

  it("goes through the form and back, in the time zone of the page", () => {
    const address = toAddress({resource: "orders", id: "42", from: "2026-06-01T12:00:00Z", before: "2026-06-02T12:00:00Z", reads: true})
    const form = toForm(address, "Europe/Vienna")
    expect([form.from, form.before]).toEqual(["2026-06-01T14:00", "2026-06-02T14:00"])
    expect(fromForm(form, "Europe/Vienna")).toEqual(address)
  })

  it("is a path another page can link to", () => {
    expect(pathTo({resource: "a&b", id: "7/8"})).toBe("~/?resource=a%26b&id=7%2F8")
  })
})

describe("the times a preset sets", () => {
  // Half past midnight in Vienna, and still the day before in UTC.
  const now = Date.parse("2026-06-01T22:30:00Z")

  it("begin at midnight of the page's time zone", () => {
    expect(timeOf("today", now, "Europe/Vienna")).toEqual({from: "2026-06-01T22:00:00.000Z"})
    expect(timeOf("yesterday", now, "Europe/Vienna")).toEqual({from: "2026-05-31T22:00:00.000Z", before: "2026-06-01T22:00:00.000Z"})
    expect(timeOf("today", now, "UTC")).toEqual({from: "2026-06-01T00:00:00.000Z"})
  })

  it("take a day with a change of the clock as long as it is", () => {
    expect(timeOf("yesterday", Date.parse("2026-03-30T10:00:00Z"), "Europe/Vienna"))
      .toEqual({from: "2026-03-28T23:00:00.000Z", before: "2026-03-29T22:00:00.000Z"})
  })

  it("reach back an hour and thirty days", () => {
    expect(timeOf("hour", now)).toEqual({from: "2026-06-01T21:30:00.000Z"})
    expect(timeOf("month", now)).toEqual({from: "2026-05-02T22:30:00.000Z"})
  })
})
