import {describe, expect, it} from "vitest"
import {
  instantToWallTime,
  wallTimeToInstant,
  addDays,
  addMonths,
  calendarMonth,
  isIsoDate,
  localDateOrder,
  monthTitle,
  parseLocalDate,
  weekdayNames,
  weekStart,
} from "../src/index.js"

describe("a date field reads the shell's locale", () => {
  it("knows the order each locale writes a date in", () => {
    expect(localDateOrder("de")).toEqual(["day", "month", "year"])
    expect(localDateOrder("en-US")).toEqual(["month", "day", "year"])
    expect(localDateOrder("en-GB")).toEqual(["day", "month", "year"])
  })

  it.each([
    ["de", "31.12.2026", "2026-12-31"],
    ["de", "1.2.2026", "2026-02-01"],
    ["de", "31.12.26", "2026-12-31"],
    ["en-US", "12/31/2026", "2026-12-31"],
    ["en-GB", "31/12/2026", "2026-12-31"],
    ["de", "2026-12-31", "2026-12-31"],
    ["en-US", "2026-12-31", "2026-12-31"],
  ])("under %s reads %s as %s", (locale, text, iso) => {
    expect(parseLocalDate(text, locale)).toBe(iso)
  })

  it("takes the current year for a date without one", () => {
    expect(parseLocalDate("24.12.", "de", "2026-06-01")).toBe("2026-12-24")
  })

  it.each([
    ["de", "31.02.2026"],
    ["de", "32.1.2026"],
    ["en-US", "31/12/2026"],
    ["de", "2026-02-30"],
    ["de", "abc"],
    ["de", "1.2.3.4"],
    ["de", ""],
  ])("under %s refuses %j", (locale, text) => {
    expect(parseLocalDate(text, locale)).toBeUndefined()
  })

  it("checks ISO text", () => {
    expect(isIsoDate("2026-12-31")).toBe(true)
    expect(isIsoDate("2026-02-29")).toBe(false)
    expect(isIsoDate("2028-02-29")).toBe(true)
  })
})

describe("a calendar's weeks", () => {
  it("starts weeks on the locale's first day", () => {
    expect(weekStart("de")).toBe(1)
    expect(weekStart("en-US")).toBe(7)
    expect(weekStart("en-GB")).toBe(1)
  })

  it("lays out a month in whole weeks from the first day", () => {
    const monday = calendarMonth("2026-12-15", 1)
    expect(monday[0]![0]).toMatchObject({date: "2026-11-30", inMonth: false, weekday: 1})
    expect(monday[0]![1]).toMatchObject({date: "2026-12-01", inMonth: true, day: 1})
    expect(monday.at(-1)!.at(-1)).toMatchObject({date: "2027-01-03", inMonth: false})
    expect(monday.every((week) => week.length === 7)).toBe(true)
    const sunday = calendarMonth("2026-12-15", 7)
    expect(sunday[0]![0]).toMatchObject({date: "2026-11-29", weekday: 7})
  })

  it("moves by days and months", () => {
    expect(addDays("2026-12-31", 1)).toBe("2027-01-01")
    expect(addDays("2026-03-01", -1)).toBe("2026-02-28")
    expect(addMonths("2026-01-31", 1)).toBe("2026-02-28")
    expect(addMonths("2026-12-15", 1)).toBe("2027-01-15")
    expect(addMonths("2026-01-15", -1)).toBe("2025-12-15")
  })

  it("names months and weekdays in the locale", () => {
    expect(monthTitle("2026-12-01", "de")).toBe("Dezember 2026")
    expect(weekdayNames("de", 1, "short")[0]).toMatch(/^Mo/)
    expect(weekdayNames("en-US", 7, "short")[0]).toBe("Sun")
  })
})

describe("a time of a day in the time zone of the page", () => {
  it("reads a time as the wall time of the zone the page shows its times in, across daylight saving time", () => {
    expect(wallTimeToInstant("2026-03-02T14:00", "Europe/Vienna")).toBe("2026-03-02T13:00:00.000Z")
    expect(wallTimeToInstant("2026-07-01T14:00", "Europe/Vienna")).toBe("2026-07-01T12:00:00.000Z")
    expect(wallTimeToInstant("2026-07-01T14:00:30", "America/New_York")).toBe("2026-07-01T18:00:30.000Z")
    expect(wallTimeToInstant("2026-07-01T14:00")).toBe(new Date(2026, 6, 1, 14, 0).toISOString())
    expect(wallTimeToInstant("yesterday", "UTC")).toBeUndefined()
  })

  it("writes an instant as the wall time that reads back as it", () => {
    expect(instantToWallTime("2026-03-02T13:00:00.000Z", "Europe/Vienna")).toBe("2026-03-02T14:00")
    expect(instantToWallTime("2026-07-01T18:00:30.900Z", "America/New_York")).toBe("2026-07-01T14:00:30")
    expect(instantToWallTime(new Date(2026, 6, 1, 14, 0))).toBe("2026-07-01T14:00")
    for (const instant of ["2026-03-29T00:59:00.000Z", "2026-03-29T01:00:00.000Z", "2026-10-25T03:00:00.000Z"]) {
      expect(wallTimeToInstant(instantToWallTime(instant, "Europe/Vienna"), "Europe/Vienna")).toBe(instant)
    }
  })
})
