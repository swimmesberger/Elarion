import {describe, expect, it} from "vitest"
import {z} from "zod"
import {
  classifyError,
  createForm,
  createLabels,
  errorLabelKeys,
  getPath,
  requiredMembers,
  setPath,
  validateWithSchema,
  visibleClientError,
} from "../src/index.js"
import {RpcError, RpcTransportError} from "./fakes.js"

// The shape the generator emits for a request: nullable members are optional on the wire.
const createInvoice = z.object({
  clientId: z.string().uuid(),
  amountCents: z.number().int().gte(1),
  note: z.string().max(10).nullish().optional(),
  address: z.object({street: z.string().min(1), extra: z.string().nullable()}),
  lines: z.array(z.object({name: z.string().min(1)})),
})

describe("required members", () => {
  it("marks members that accept neither a missing value nor null, nested objects followed", () => {
    expect([...requiredMembers(createInvoice)].sort()).toEqual(["address", "address.street", "amountCents", "clientId", "lines"])
  })

  it("marks nothing for a schema without members", () => {
    expect(requiredMembers(z.unknown()).size).toBe(0)
  })
})

describe("client validation", () => {
  it("keys messages by the server's path notation", async () => {
    const errors = await validateWithSchema(createInvoice, {
      clientId: "x",
      amountCents: 0,
      address: {street: "", extra: null},
      lines: [{name: "ok"}, {name: ""}],
    })
    expect(Object.keys(errors).sort()).toEqual(["address.street", "amountCents", "clientId", "lines[1].name"])
  })

  it("shows a field's message once it was left or the form submitted", async () => {
    const form = createForm({initialValues: {clientId: "", amountCents: 0}, schema: createInvoice})
    await new Promise((resolve) => setTimeout(resolve))
    expect(visibleClientError(form.getSnapshot(), "clientId")).toBeUndefined()
    form.touch("clientId")
    await new Promise((resolve) => setTimeout(resolve))
    expect(visibleClientError(form.getSnapshot(), "clientId")).toBeDefined()
    expect(visibleClientError(form.getSnapshot(), "amountCents")).toBeUndefined()
    expect(await form.validate()).toBe(false)
    expect(visibleClientError(form.getSnapshot(), "amountCents")).toBeDefined()
  })

  it("passes valid values and marks required members", async () => {
    const form = createForm({
      initialValues: {
        clientId: "7c9e6679-7425-40de-944b-e07fc1f90ae7",
        amountCents: 100,
        address: {street: "Main", extra: null},
        lines: [],
      },
      schema: createInvoice,
    })
    expect(await form.validate()).toBe(true)
    expect(form.getSnapshot().required.has("clientId")).toBe(true)
    expect(form.getSnapshot().required.has("note")).toBe(false)
  })

  it("sets nested values without touching the original", () => {
    const original = {address: {street: "a"}, lines: [{name: "x"}]}
    const next = setPath(original, "lines[0].name", "y")
    expect(getPath(next, "lines[0].name")).toBe("y")
    expect(original.lines[0]?.name).toBe("x")
    expect(next.address).toBe(original.address)
  })
})

describe("error states", () => {
  it.each([
    "validation",
    "not_found",
    "conflict",
    "forbidden",
    "business_rule",
    "unauthorized",
    "decision_required",
    "rate_limited",
    "internal",
  ] as const)("classifies the error kind %s", (kind) => {
    expect(classifyError(new RpcError(kind, "some.code", "m")).kind).toBe(kind)
  })

  it.each([
    [400, "validation"],
    [401, "unauthorized"],
    [403, "forbidden"],
    [404, "not_found"],
    [409, "conflict"],
    [422, "business_rule"],
    [429, "rate_limited"],
    [500, "internal"],
    [418, "internal"],
  ] as const)("classifies an error without a kind it knows by the status %i as %s", (status, kind) => {
    const error = Object.assign(new Error("m"), {name: "RpcError", status, code: "some.code"})
    expect(classifyError(error).kind).toBe(kind)
    expect(classifyError(Object.assign(error, {kind: "newer_kind"})).kind).toBe(kind)
  })

  it("keeps the stable code, the payload and the support reference", () => {
    const view = classifyError(new RpcError("internal", "internal", "Boom", undefined, "ref-1"))
    expect(view).toMatchObject({kind: "internal", code: "internal", reference: "ref-1", retryable: true})
  })

  it("judges retries by the code and the status", () => {
    expect(classifyError(new RpcError("conflict", "concurrency.contended", "Lost")).retryable).toBe(true)
    expect(classifyError(new RpcError("conflict", "concurrency.conflict", "Reload")).retryable).toBe(false)
    const limited = Object.assign(new Error("Slow down"), {name: "RpcError", status: 429, code: "rate_limited"})
    expect(classifyError(limited)).toMatchObject({kind: "rate_limited", retryable: true})
  })

  // Spec 0162, "Page and server do not fit together".
  it("names a page and a server that do not fit together, and offers a retry only where nothing was carried out", () => {
    const unknown = Object.assign(new Error("There is no operation 'x'."), {name: "RpcError", status: 404, kind: "not_found", code: "operation.not_found"})
    expect(classifyError(unknown)).toMatchObject({kind: "contract_mismatch", code: "operation.not_found", retryable: true})

    const refused = (readOnly: boolean) => Object.assign(new Error("m"), {name: "RpcResultValidationError", readOnly, fieldErrors: {id: ["Required"]}})
    // The errors of the answer are no errors of a form.
    expect(classifyError(refused(true))).toMatchObject({kind: "contract_mismatch", code: "contract_mismatch", retryable: true, fieldErrors: {}})
    expect(classifyError(new Error("mapped", {cause: refused(false)}))).toMatchObject({kind: "contract_mismatch", retryable: false})
  })

  it("says what helps, and that a command was carried out, in texts the application can replace", () => {
    const labels = createLabels({messages: {"elarion.error.contract_mismatch.title": "Passt nicht zusammen"}})
    const refused = (readOnly: boolean) => classifyError(Object.assign(new Error("m"), {name: "RpcResultValidationError", readOnly}))
    expect(labels.t(errorLabelKeys(refused(true)).title)).toBe("Passt nicht zusammen")
    expect(labels.t(errorLabelKeys(refused(true)).description)).toContain("try again")
    expect(labels.t(errorLabelKeys(refused(false)).description)).toContain("It was carried out")
    expect(labels.t(errorLabelKeys(refused(false)).description)).not.toContain("try again")
    expect(errorLabelKeys("contract_mismatch").description).toBe("elarion.error.contract_mismatch.description")
  })

  it("judges an error wrapped by the application's mapError by its cause", () => {
    const wrapped = new Error("Nicht gefunden", {cause: new RpcError("not_found", "not_found", "Not found")})
    expect(classifyError(wrapped)).toMatchObject({kind: "not_found", message: "Not found"})
  })

  it("tells unavailable, timeout, network and cancelled apart", () => {
    expect(classifyError(new RpcTransportError(503)).kind).toBe("unavailable")
    // A 503 with a problem details body is unavailable too.
    const maintenance = Object.assign(new Error("Maintenance"), {name: "RpcError", status: 503, kind: "internal", code: "internal"})
    expect(classifyError(maintenance)).toMatchObject({kind: "unavailable", retryable: true})
    const timeout = new Error("slow")
    timeout.name = "RpcTimeoutError"
    expect(classifyError(timeout).kind).toBe("timeout")
    expect(classifyError(new TypeError("Failed to fetch")).kind).toBe("network")
    const abort = new Error("aborted")
    abort.name = "AbortError"
    expect(classifyError(abort).kind).toBe("cancelled")
  })

  it("reads the client's params validation by field", () => {
    const local = Object.assign(new Error("Invalid params"), {
      name: "RpcParamsValidationError",
      fieldErrors: {email: ["Invalid email"], "": ["Empty"]},
    })
    expect(classifyError(local)).toMatchObject({kind: "validation", fieldErrors: {email: ["Invalid email"]}, formErrors: ["Empty"]})
  })
})

describe("labels", () => {
  it("prefers the application's text, falls back to Elarion's, then to the key", () => {
    const labels = createLabels({messages: {"elarion.action.cancel": "Abbrechen", "billing.title": "Rechnungen"}})
    expect(labels.t("elarion.action.cancel")).toBe("Abbrechen")
    expect(labels.t("elarion.action.close")).toBe("Close")
    expect(labels.t("billing.title")).toBe("Rechnungen")
    expect(labels.t("unknown.key")).toBe("unknown.key")
  })

  it("fills placeholders", () => {
    expect(createLabels().t("elarion.pager.page-of", {page: 2, pages: 5})).toBe("Page 2 of 5")
  })

  it("formats money from minor units and a calendar date without moving it", () => {
    const labels = createLabels({locale: "en-US", timeZone: "Pacific/Honolulu"})
    expect(labels.formatMoney(1999, "EUR", {fromMinorUnits: true})).toBe("€19.99")
    expect(labels.formatDate("2026-12-06")).toBe("Dec 6, 2026")
  })
})

describe("control issues", () => {
  it("shows a control's message like a client message and keeps the form from validating", async () => {
    const form = createForm({initialValues: {dueDate: undefined as string | undefined}})
    form.setIssue("dueDate", "Enter a date like 31.12.2026.")
    form.touch("dueDate")
    await Promise.resolve()
    expect(visibleClientError(form.getSnapshot(), "dueDate")).toBe("Enter a date like 31.12.2026.")
    expect(await form.validate()).toBe(false)
    form.setIssue("dueDate", undefined)
    expect(await form.validate()).toBe(true)
  })

  it("puts a control's message before the schema's for the same field", async () => {
    const form = createForm({initialValues: {name: ""}, schema: z.object({name: z.string().min(1, "Required")})})
    form.setIssue("name", "Not a name")
    expect(await form.validate()).toBe(false)
    expect(form.getSnapshot().errors.name).toEqual(["Not a name", "Required"])
    form.reset()
    expect(await form.validate()).toBe(false)
    expect(form.getSnapshot().errors.name).toEqual(["Required"])
  })
})

