import {describe, expect, it} from "vitest"
import {matchedParts} from "../src/index.js"
// The cases the database function answers in Elarion.Tests, so that the browser marks what the server found.
import cases from "./search-text.json" with {type: "json"}

const marked = (text: string, typed: string) =>
  matchedParts(text, typed).map((part) => (part.match ? `[${part.text}]` : part.text)).join("")

// How a typed word is split, as the server splits it: a word without a letter or digit is none.
const words = (typed: string) => typed.split(/\s+/).filter((word) => /[\p{L}\p{N}]/u.test(word))

const marks = (text: string, typed: string) => matchedParts(text, typed).some((part) => part.match)

describe("matchedParts marks what the server found (spec 0166, FR-018)", () => {
  it.each(cases.found)("marks every word in %j for %j", (text = "", typed = "") => {
    for (const word of words(typed)) expect(marks(text, word)).toBe(true)
  })

  it.each(cases.missed)("leaves at least one word unmarked in %j for %j", (text = "", typed = "") => {
    expect(words(typed).every((word) => marks(text, word))).toBe(false)
  })

  it.each([
    ["Müller Straßenbau GmbH", "strassenb mue", "[Mü]ller [Straßenb]au GmbH"],
    ["Mueller Bau", "müller", "[Mueller] Bau"],
    ["Mu\u0308ller", "muller", "[Mu\u0308ller]"],
    ["Jäger AG Lager", "ag", "Jäger [AG] Lager"],
    ["😀 Koch 😎", "😎 koch", "😀 [Koch] 😎"],
    ["C-2026-00017", "00017", "C-2026-[00017]"],
    ["hans.mueller@example.com, com", "example.com", "hans.mueller@[example.com], com"],
    ["Søren Æther Łódź", "soeren aeth lodz", "[Søren] [Æth]er [Łódź]"],
    ["ΟΔΟΣ", "οδος", "[ΟΔΟΣ]"],
    ["a+b (c", "+(", "a+b (c"],
    ["Koch", "", "Koch"],
    ["", "koch", ""],
  ])("marks %j for %j as %j", (text, typed, expected) => {
    expect(marked(text, typed)).toBe(expected)
  })

  it("answers a name that is a tag as text, unchanged", () => {
    const name = "<img src=x onerror=alert(1)> Müller"
    const parts = matchedParts(name, "img mull")
    expect(parts.map((part) => part.text).join("")).toBe(name)
    expect(parts.filter((part) => part.match).map((part) => part.text)).toEqual(["img", "Müll"])
  })
})
