import {describe, expect, it, vi} from "vitest"
import {createCommand} from "../src/index.js"
import {decisionError, RpcError, validationError} from "./fakes.js"

describe("command", () => {
  it("goes from pending to succeeded and reports the result", async () => {
    const onSuccess = vi.fn()
    const command = createCommand<{ name: string }, { id: string }>({send: async () => ({id: "1"}), onSuccess})
    const outcome = command.submit({name: "a"})
    expect(command.getSnapshot().status).toBe("pending")
    expect(await outcome).toEqual({status: "succeeded", result: {id: "1"}})
    expect(command.getSnapshot()).toMatchObject({status: "succeeded", result: {id: "1"}, params: {name: "a"}})
    expect(onSuccess).toHaveBeenCalledWith({id: "1"}, {name: "a"})
  })

  it("puts a server validation error on its fields and keeps form messages apart", async () => {
    const onError = vi.fn()
    const command = createCommand({
      send: async () => {
        throw new RpcError("validation", "validation", "Invalid.", {
          errors: ["Email is taken.", "Totals do not match."],
          fieldErrors: {email: ["Email is taken."], "": ["Totals do not match."]},
        })
      },
      onError,
    })
    const outcome = await command.submit({})
    expect(outcome.status).toBe("failed")
    expect(command.getSnapshot().fieldErrors).toEqual({email: ["Email is taken."]})
    expect(command.getSnapshot().formErrors).toEqual(["Totals do not match."])
    expect(onError).not.toHaveBeenCalled()
  })

  it("removes a field's server message once the field changed", async () => {
    const command = createCommand({
      send: async () => {
        throw validationError({email: ["Email is taken."], name: ["Too long."]})
      },
    })
    await command.submit({})
    command.clearFieldError("email")
    expect(command.getSnapshot().fieldErrors).toEqual({name: ["Too long."]})
  })

  it("reports a failure by kind to onError", async () => {
    const onError = vi.fn()
    const command = createCommand({
      send: async () => {
        throw new RpcError("forbidden", "forbidden", "No.")
      },
      onError,
    })
    await command.submit({})
    expect(command.getSnapshot().error?.kind).toBe("forbidden")
    expect(onError).toHaveBeenCalledWith(expect.objectContaining({kind: "forbidden"}), {})
  })

  it("asks a declared decision and sends the call again with the answer", async () => {
    const send = vi.fn(async (params: { amount?: number; decisions?: unknown[] }) => {
      if (params.decisions === undefined) throw decisionError("invoice.duplicate", "A duplicate exists.", {number: "7"})
      return {ok: true}
    })
    const command = createCommand({
      send,
      decisionQuestion: (error) =>
        error instanceof RpcError && error.isDecisionRequired
          ? {code: error.code, message: error.message, options: ["keep", "replace"], perItem: false, data: error.data}
          : undefined,
    })
    const outcome = command.submit({amount: 1})
    await vi.waitFor(() => expect(command.getSnapshot().status).toBe("deciding"))
    expect(command.getSnapshot().decision).toMatchObject({code: "invoice.duplicate", options: ["keep", "replace"]})
    command.answer("replace")
    expect(await outcome).toEqual({status: "succeeded", result: {ok: true}})
    expect(send).toHaveBeenLastCalledWith({amount: 1, decisions: [{code: "invoice.duplicate", option: "replace"}]})
  })

  it("answers a per-item decision with one option per item", async () => {
    const send = vi.fn(async (params: { decisions?: unknown[] }) => {
      if (params.decisions === undefined) throw decisionError("rows.duplicate", "Duplicates.")
      return "done"
    })
    const command = createCommand({
      send,
      decisionQuestion: (error) => ({code: (error as RpcError).code, message: "", options: ["skip", "import"], perItem: true, data: undefined}),
    })
    const outcome = command.submit({})
    await vi.waitFor(() => expect(command.getSnapshot().status).toBe("deciding"))
    command.answer({"1": "skip", "2": "import"})
    await outcome
    expect(send).toHaveBeenLastCalledWith({
      decisions: [
        {code: "rows.duplicate", item: "1", option: "skip"},
        {code: "rows.duplicate", item: "2", option: "import"},
      ],
    })
  })

  it("treats an undeclared decision as a confirmation", async () => {
    const send = vi.fn(async (params: { decisions?: unknown[] }) => {
      if (params.decisions === undefined) throw decisionError("delete.confirm", "Delete for good?")
      return "deleted"
    })
    const command = createCommand({send})
    const outcome = command.submit({})
    await vi.waitFor(() => expect(command.getSnapshot().decision?.options).toEqual([]))
    command.answer(undefined)
    await outcome
    expect(send).toHaveBeenLastCalledWith({decisions: [{code: "delete.confirm"}]})
  })

  it("ends as cancelled when the person declines a decision", async () => {
    const command = createCommand({
      send: async () => {
        throw decisionError("x", "?")
      },
    })
    const outcome = command.submit({})
    await vi.waitFor(() => expect(command.getSnapshot().status).toBe("deciding"))
    command.cancelDecision()
    expect(await outcome).toEqual({status: "cancelled"})
    expect(command.getSnapshot().status).toBe("idle")
  })

  it("previews, then commits the previewed outcome with its fingerprint", async () => {
    const send = vi.fn(async (_params: { file?: string; preview?: boolean }) => ({lines: 3, previewFingerprint: "f1"}))
    const onSuccess = vi.fn()
    const command = createCommand({send, preview: true, onSuccess})
    expect(await command.submit({file: "a"})).toEqual({status: "previewed", outcome: {lines: 3, previewFingerprint: "f1"}})
    expect(send).toHaveBeenLastCalledWith({file: "a", preview: true, previewFingerprint: null})
    expect(onSuccess).not.toHaveBeenCalled()
    expect(await command.commit()).toMatchObject({status: "succeeded"})
    expect(send).toHaveBeenLastCalledWith({file: "a", preview: false, previewFingerprint: "f1"})
    expect(onSuccess).toHaveBeenCalledTimes(1)
  })

  it("shows the new outcome when the commit is refused because it changed", async () => {
    const send = vi.fn(async (params: { preview?: boolean }) => {
      if (params.preview) return {lines: 3, previewFingerprint: "f1"}
      throw new RpcError("conflict", "preview.changed", "Changed.", {lines: 4, previewFingerprint: "f2"})
    })
    const command = createCommand({send, preview: true})
    await command.submit({})
    expect(await command.commit()).toEqual({status: "previewed", outcome: {lines: 4, previewFingerprint: "f2"}})
    expect(command.getSnapshot().preview).toEqual({outcome: {lines: 4, previewFingerprint: "f2"}, changed: true})
  })

  it("does not say that a preview was carried out when the page cannot read its answer (spec 0162)", async () => {
    const refused = Object.assign(new Error("m"), {name: "RpcResultValidationError", readOnly: false})
    const send = vi.fn(async (_params: { preview?: boolean }) => {
      throw refused
    })
    const previewed = createCommand({send, preview: true})
    expect(await previewed.submit({})).toMatchObject({status: "failed", error: {kind: "contract_mismatch", retryable: true}})
    const sent = createCommand({send})
    expect(await sent.submit({})).toMatchObject({status: "failed", error: {kind: "contract_mismatch", retryable: false}})
  })

  it("drops a preview without applying it", async () => {
    const send = vi.fn(async () => ({previewFingerprint: "f"}))
    const command = createCommand({send, preview: true})
    await command.submit({})
    command.discardPreview()
    expect(command.getSnapshot()).toMatchObject({status: "idle", preview: undefined})
    expect(send).toHaveBeenCalledTimes(1)
  })

  it("notifies subscribers of every change", async () => {
    const command = createCommand({send: async () => 1})
    const listener = vi.fn()
    const unsubscribe = command.subscribe(listener)
    await command.submit({})
    unsubscribe()
    command.reset()
    expect(listener).toHaveBeenCalledTimes(2)
  })
})
