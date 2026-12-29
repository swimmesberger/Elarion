import {describe, expect, it} from "vitest"
import {z} from "zod"
import {
  durationKind,
  durationMinutes,
  durationValue,
  createLabels,
  formatDuration,
  formatTimeSpan,
  fromTimeSpan,
  parseDuration,
  toTimeSpan,
} from "../src/index.js"

// The exact pattern .NET's JsonSchemaExporter writes for a TimeSpan, which the client generator turns into a regex.
const TIMESPAN_PATTERN = "^-?(\\d+\\.)?\\d{2}:\\d{2}:\\d{2}(\\.\\d{1,7})?$"

describe("a duration field reads what people write", () => {
  it.each([
    ["1:30", 90],
    ["0:05", 5],
    ["1.5", 90],
    ["1.5h", 90],
    ["1.5 h", 90],
    ["90m", 90],
    ["90 min", 90],
    ["1h 30m", 90],
    ["1h30m", 90],
    ["2h", 120],
    [".25", 15],
    ["  1:30  ", 90],
  ])("reads %s as %i minutes", (text, minutes) => {
    expect(parseDuration(text, {locale: "en"})).toBe(minutes)
  })

  it("reads a decimal comma only where the locale writes one", () => {
    expect(parseDuration("1,5", {locale: "de"})).toBe(90)
    expect(parseDuration("1,5h", {locale: "de"})).toBe(90)
    expect(parseDuration("1.5", {locale: "de"})).toBe(90)
    expect(parseDuration("1,5", {locale: "en"})).toBeUndefined()
  })

  it("reads a bare number as hours by default and as minutes on request", () => {
    expect(parseDuration("2")).toBe(120)
    expect(parseDuration("45", {bare: "minutes"})).toBe(45)
  })

  it("rounds to whole minutes, half away from zero", () => {
    expect(parseDuration("0.01")).toBe(1)
    expect(parseDuration("0.5m")).toBe(1)
    expect(parseDuration("-0.5m")).toBe(-1)
    expect(parseDuration("0.004")).toBe(0)
  })

  it.each(["", "abc", "1:75", "1h 2h", "h", "1.2.3", "1:30:00:00"])("refuses %j", (text) => {
    expect(parseDuration(text)).toBeUndefined()
  })

  it("reads a sign, which the field refuses unless its minimum allows it", () => {
    expect(parseDuration("-1:30")).toBe(-90)
  })

  it("shows a duration as h:mm", () => {
    expect(formatDuration(90)).toBe("1:30")
    expect(formatDuration(5)).toBe("0:05")
    expect(formatDuration(1500)).toBe("25:00")
    expect(formatDuration(-5)).toBe("-0:05")
  })
})

describe("TimeSpan text", () => {
  it("writes and reads .NET TimeSpan text", () => {
    expect(toTimeSpan(90)).toBe("01:30:00")
    expect(toTimeSpan(1530)).toBe("1.01:30:00")
    expect(toTimeSpan(-90)).toBe("-01:30:00")
    expect(fromTimeSpan("01:30:00")).toBe(90)
    expect(fromTimeSpan("1.01:30:00")).toBe(1530)
    expect(fromTimeSpan("00:00:30")).toBe(1)
    expect(fromTimeSpan("00:01:30.5000000")).toBe(2)
    expect(fromTimeSpan("1:30")).toBeUndefined()
  })

  it("matches the exporter's pattern for every value it writes", () => {
    const pattern = new RegExp(TIMESPAN_PATTERN)
    for (const minutes of [0, 5, 90, 1439, 1440, 1530, -90]) expect(toTimeSpan(minutes)).toMatch(pattern)
  })

  it("reads either kind of member value", () => {
    expect(durationMinutes(90)).toBe(90)
    expect(durationMinutes("01:30:00")).toBe(90)
    expect(durationMinutes(undefined)).toBeUndefined()
    expect(durationValue(90, "timespan")).toBe("01:30:00")
    expect(durationValue(90, "minutes")).toBe(90)
  })
})

describe("how a member carries a duration", () => {
  const schema = z.object({
    minutes: z.number().int(),
    optionalMinutes: z.number().int().nullish(),
    span: z.string().regex(new RegExp(TIMESPAN_PATTERN)),
    optionalSpan: z.string().regex(new RegExp(TIMESPAN_PATTERN)).nullish(),
    nested: z.object({span: z.string().regex(new RegExp(TIMESPAN_PATTERN))}).nullish(),
  })

  it("tells whole minutes from TimeSpan text by the request schema", () => {
    expect(durationKind(schema, "minutes")).toBe("minutes")
    expect(durationKind(schema, "optionalMinutes")).toBe("minutes")
    expect(durationKind(schema, "span")).toBe("timespan")
    expect(durationKind(schema, "optionalSpan")).toBe("timespan")
    expect(durationKind(schema, "nested.span")).toBe("timespan")
  })

  it("takes whole minutes when the form has no schema or no such member", () => {
    expect(durationKind(undefined, "minutes")).toBe("minutes")
    expect(durationKind(schema, "missing")).toBe("minutes")
  })
})

describe("a TimeSpan in the reader's language", () => {
  const labels = createLabels({locale: "en-GB"})

  it.each([
    ["7.00:00:00", "7 days"],
    ["90.12:30:00", "90 days 12 hours"],
    ["1.00:05:00", "1 day"],
    ["02:30:10", "2 hours 30 minutes"],
    ["00:00:45", "45 seconds"],
    ["00:00:00.5000000", "0 seconds"],
    ["soon", "soon"],
  ])("writes %s as %s", (text, expected) => {
    expect(formatTimeSpan(text, labels, "long").replaceAll("\u00a0", " ")).toBe(expected)
  })

  it("is short unless asked", () => {
    expect(formatTimeSpan("02:30:00", labels)).toBe(formatTimeSpan("02:30:00", labels, "short"))
    expect(formatTimeSpan("02:30:00", labels)).not.toBe(formatTimeSpan("02:30:00", labels, "long"))
  })
})
