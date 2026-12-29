// What a typed text can be, the time a trace is looked for in, and a long text in a short place.
import {describe, expect, it} from "vitest"
import {shorten, traceTime} from "../src/index.js"

const NOW = Date.parse("2026-06-15T12:00:00Z")
const DAY = 86_400_000

describe("the time a trace is looked for in", () => {
  it("is the 31 days up to an hour from now when none is set", () => {
    const {from, before} = traceTime({}, NOW)
    expect(before).toBe("2026-06-15T13:00:00.000Z")
    expect(Date.parse(before) - Date.parse(from)).toBe(31 * DAY)
  })

  it("keeps what is set, and opens the other part as far as the lists take it", () => {
    expect(traceTime({from: "2026-01-01T00:00:00Z", before: null}, NOW)).toEqual({from: "2026-01-01T00:00:00Z", before: "2026-02-01T00:00:00.000Z"})
    expect(traceTime({from: "2026-06-14T00:00:00Z"}, NOW).before).toBe("2026-06-15T13:00:00.000Z")
    expect(traceTime({before: "2026-02-01T00:00:00Z"}, NOW)).toEqual({from: "2026-01-01T00:00:00.000Z", before: "2026-02-01T00:00:00Z"})
    expect(traceTime({from: "a", before: "b"}, NOW)).toEqual({from: "a", before: "b"})
  })
})

describe("a text in a short place", () => {
  it("is one line, cut with an ellipsis", () => {
    expect(shorten("The service\n  did not answer.")).toBe("The service did not answer.")
    expect(shorten("x".repeat(80))).toHaveLength(80)
    expect(shorten("x".repeat(81))).toBe(`${"x".repeat(79)}…`)
  })
})
