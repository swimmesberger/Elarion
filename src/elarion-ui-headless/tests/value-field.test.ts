import {describe, expect, it} from "vitest"
import {
  createForm, createLabels, formatValue, parseTimeSpan, requiredMembers, timeSpanSeconds, valueFieldSchema, valueLimits, valueToSend,
  type ValueField,
} from "../src/index.js"

const labels = createLabels({locale: "en", timeZone: "UTC"})

/** The messages of a form whose member `value` is described by `field`. */
async function messagesOf(field: ValueField, value: unknown, locale = labels) {
  const form = createForm({initialValues: {value}, schema: valueFieldSchema("value", field), labels: () => locale})
  await form.validate()
  return form.getSnapshot().errors
}

describe("The schema of a value field words what the declaration refuses", () => {
  it.each<[string, ValueField, unknown, string | undefined]>([
    ["a missing value", {kind: "Integer", isRequired: true}, undefined, "Fill this in."],
    ["a missing value that may be left out", {kind: "Integer"}, undefined, undefined],
    ["an empty text that must have a character", {kind: "Text", isRequired: true, minLength: 1}, "", "Fill this in."],
    ["an empty text that may be empty", {kind: "Text", isRequired: true}, "", undefined],
    ["a number below its limit", {kind: "Integer", minimum: "1", maximum: "10"}, 0, "Enter 1 or more."],
    ["a number at its limit", {kind: "Integer", minimum: "1", maximum: "10"}, 10, undefined],
    ["a number at an exclusive limit", {kind: "Decimal", minimum: "0", minimumIsExclusive: true}, 0, "Enter more than 0."],
    ["a fraction where a whole number is wanted", {kind: "Integer"}, 1.5, "Enter a whole number."],
    ["too many decimal places", {kind: "Decimal", maxDecimalPlaces: 2}, 1.005, "Enter a multiple of 0.01."],
    ["allowed decimal places", {kind: "Decimal", maxDecimalPlaces: 2}, 0.29, undefined],
    ["a long text", {kind: "Text", maxLength: 3}, "abcd", "Use at most 3 characters."],
    ["a day before the first", {kind: "Date", minimum: "2026-01-01"}, "2025-12-31", "Pick Jan 1, 2026 or later."],
    ["a duration over its limit", {kind: "Duration", maximum: "1.00:00:00"}, "1.00:00:01", "Enter 1.00:00:00 or less."],
    ["a duration of days below a limit in hours", {kind: "Duration", minimum: "23:00:00"}, "2.00:00:00", undefined],
    ["a value that is no choice", {kind: "Choice", choices: [{value: "A4", name: "A4"}]}, "A5", "Choose one of the options."],
    ["a text that only .NET's pattern can judge", {kind: "Text", pattern: "^(?<year>\\d+)$"}, "abc", undefined],
  ])("%s", async (_name, field, value, message) => {
    expect((await messagesOf(field, value)).value?.[0]).toBe(message)
  })

  it("puts a record's messages on its members and marks the required ones", async () => {
    const field: ValueField = {
      kind: "Record", isRequired: true,
      members: [{name: "host", kind: "Text", isRequired: true, minLength: 1}, {name: "port", kind: "Integer", maximum: "65535"}],
    }
    const errors = await messagesOf(field, {host: "", port: 70000})
    expect(errors["value.host"]).toEqual(["Fill this in."])
    expect(errors["value.port"]).toEqual(["Enter 65,535 or less."])
    expect([...requiredMembers(valueFieldSchema("value", field))]).toEqual(["value", "value.host"])
  })

  it("asks for no member of a record that may be left out and was not begun", async () => {
    const field: ValueField = {kind: "Record", members: [{name: "host", kind: "Text", isRequired: true}, {name: "port", kind: "Integer"}]}
    expect(await messagesOf(field, {host: undefined, port: undefined})).toEqual({})
    expect((await messagesOf(field, {host: undefined, port: 25}))["value.host"]).toEqual(["Fill this in."])
  })

  it("words its messages in the shell's language", async () => {
    const german = createLabels({locale: "de", messages: {"elarion.validation.too-small": "Mindestens {min}."}})
    expect((await messagesOf({kind: "Decimal", minimum: "1000.5"}, 1, german)).value).toEqual(["Mindestens 1.000,5."])
  })
})

describe("What is sent for a value", () => {
  it.each<[string, ValueField, unknown, unknown]>([
    ["nothing typed", {kind: "Integer"}, undefined, null],
    ["a value", {kind: "Boolean"}, false, false],
    ["an untouched record that may be left out", {kind: "Record", members: []}, {host: undefined}, null],
    ["a required record", {kind: "Record", isRequired: true, members: []}, {host: undefined}, {host: undefined}],
  ])("%s", (_name, field, value, sent) => expect(valueToSend(field, value)).toEqual(sent))
})

describe("The limits of a value in words", () => {
  it.each<[ValueField, string | undefined]>([
    [{kind: "Integer", minimum: "1", maximum: "10"}, "1 to 10."],
    [{kind: "Integer", minimum: "1", maximum: "2147483647"}, "1 or more."],
    [{kind: "Decimal", minimum: "0", minimumIsExclusive: true, maximum: "100", maxDecimalPlaces: 2}, "More than 0. 100 or less. Up to 2 decimal places."],
    [{kind: "Duration", minimum: "00:00:30"}, "00:00:30 or more."],
    [{kind: "Text", minLength: 1, maxLength: 1000}, "Up to 1,000 characters."],
    [{kind: "Boolean"}, undefined],
  ])("%j", (field, text) => expect(valueLimits(field, labels)).toBe(text))
})

describe("A value as a page shows it", () => {
  it.each<[ValueField, unknown, string]>([
    [{kind: "Integer"}, null, "Not set"],
    [{kind: "Integer"}, 0, "0"],
    [{kind: "Boolean"}, false, "No"],
    [{kind: "Text"}, "", "Empty"],
    [{kind: "Date"}, "2026-12-31", "Dec 31, 2026"],
    [{kind: "Choice", choices: [{value: 1, name: "Letter"}]}, 1, "Letter"],
    [{kind: "Json"}, {a: 1}, '{"a":1}'],
  ])("%j %j", (field, value, text) => expect(formatValue(field, value, labels)).toBe(text))
})

describe("A duration to the second", () => {
  it.each([
    ["30s", "00:00:30"], ["1h 30m", "01:30:00"], ["1d2h", "1.02:00:00"], ["90 min", "01:30:00"], ["1:30", "01:30:00"],
    ["1:30:15", "01:30:15"], ["1.02:00:00", "1.02:00:00"], ["-00:00:05", "-00:00:05"], ["36:00:00", "1.12:00:00"], ["00:00:00.5", "00:00:00.5"],
  ])("reads %s as %s", (text, value) => expect(parseTimeSpan(text)).toBe(value))

  it.each(["", "soon", "5", "1:75", "h"])("reads %j as none", (text) => expect(parseTimeSpan(text)).toBeUndefined())

  it.each([["1.00:00:01.5", 86401.5], ["-00:01:00", -60]])("%s has %d seconds", (text, seconds) => expect(timeSpanSeconds(text)).toBe(seconds))
})
