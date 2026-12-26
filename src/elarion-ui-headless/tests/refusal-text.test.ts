import {describe, expect, it} from "vitest"
import {createLabels, refusalText} from "../src/index.js"

describe("refusalText", () => {
  const labels = createLabels({messages: {"permission.invoices.void": "Invoices: Void"}})

  it("says nothing about an allowed call", () => {
    expect(refusalText(labels, {allowed: true, serverChecks: true})).toBeUndefined()
  })

  it("names what is missing by its label, else by its own name", () => {
    expect(refusalText(labels, {allowed: false, reason: "permission", missing: "invoices.void"})).toBe("You lack the permission Invoices: Void.")
    expect(refusalText(labels, {allowed: false, reason: "permission", missing: "invoices.send"})).toBe("You lack the permission invoices.send.")
    expect(refusalText(labels, {allowed: false, reason: "role", missing: "admin"})).toBe("You lack the role admin.")
  })

  it("has a text for every other reason", () => {
    expect(refusalText(labels, {allowed: false, reason: "unauthenticated"})).toBe("Sign in to do this.")
    expect(refusalText(labels, {allowed: false, reason: "params", member: "kind"})).toBe(labels.t("elarion.error.forbidden.description"))
  })
})
