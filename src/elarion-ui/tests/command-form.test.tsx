import {describe, expect, it, vi} from "vitest"
import {act, render, screen, waitFor} from "@testing-library/react"
import {userEvent} from "@testing-library/user-event"
import {useCommand, useCommandForm} from "@swimmesberger/elarion-ui-headless/react"
import {
  CommandForm,
  DecisionDialog,
  ErrorState,
  NumberField,
  PreviewDialog,
  TextField,
  useConfirmDialog,
} from "../src/index.js"
import {fakeClient, providers, violations, type Handler} from "./harness.js"

function CreateInvoice({client, onCreated}: { client: ReturnType<typeof fakeClient>["client"]; onCreated?: () => void }) {
  const command = useCommand(client, "invoices.create", {onSuccess: onCreated})
  const form = useCommandForm(command, {initialValues: {number: "", amountCents: undefined as number | undefined, note: undefined as string | undefined}})
  return (
    <CommandForm form={form} submitLabel="Create">
      <TextField name="number" label="Number"/>
      <NumberField name="amountCents" label="Amount in cents"/>
      <TextField name="note" label="Note"/>
    </CommandForm>
  )
}

const rejecting = (fieldErrors: Record<string, string[]>): Handler => async () => {
  throw Object.assign(new Error("Invalid"), {
    status: 400,
    kind: "validation",
    code: "validation",
    data: {errors: Object.values(fieldErrors).flat(), fieldErrors},
  })
}

describe("CommandForm", () => {
  it("marks required fields from the schema's nullability", () => {
    const {client} = fakeClient()
    const {wrapper} = providers()
    render(<CreateInvoice client={client}/>, {wrapper})
    expect(screen.getByLabelText(/Number/).getAttribute("aria-required")).toBe("true")
    expect(screen.getByLabelText(/Note/).getAttribute("aria-required")).toBe("false")
  })

  it("validates on the client and sends nothing while a field is invalid", async () => {
    const {client, calls} = fakeClient()
    const {wrapper} = providers()
    render(<CreateInvoice client={client}/>, {wrapper})
    await userEvent.click(screen.getByRole("button", {name: "Create"}))
    await waitFor(() => expect(screen.getByLabelText(/Number/).getAttribute("aria-invalid")).toBe("true"))
    expect(screen.getByLabelText(/Amount/).getAttribute("aria-invalid")).toBe("true")
    // Spec 0119: a text for the person, not the validation library's.
    const message = document.getElementById(screen.getByLabelText(/Number/).getAttribute("aria-describedby") ?? "")
    expect(message?.textContent).toBe("Fill this in.")
    expect(calls.filter((call) => call.method === "invoices.create")).toHaveLength(0)
  })

  it("sends the values typed from the keyboard and resets after a success", async () => {
    const {client, calls} = fakeClient()
    const onCreated = vi.fn()
    const {wrapper} = providers()
    render(<CreateInvoice client={client} onCreated={onCreated}/>, {wrapper})
    const user = userEvent.setup()
    await user.tab()
    await user.keyboard("INV-7")
    await user.tab()
    await user.keyboard("1999{Enter}")
    await waitFor(() => expect(onCreated).toHaveBeenCalled())
    expect(calls.at(-1)).toEqual({method: "invoices.create", params: {number: "INV-7", amountCents: 1999, note: undefined}})
    expect((screen.getByLabelText(/Number/) as HTMLInputElement).value).toBe("")
  })

  it("puts the server's message on its field and the rest above the buttons", async () => {
    const {client} = fakeClient(rejecting({number: ["The number is taken."], "": ["The period is closed."]}))
    const {wrapper} = providers()
    render(<CreateInvoice client={client}/>, {wrapper})
    await userEvent.type(screen.getByLabelText(/Number/), "INV-1")
    await userEvent.type(screen.getByLabelText(/Amount/), "5")
    await userEvent.click(screen.getByRole("button", {name: "Create"}))
    const number = screen.getByLabelText(/Number/)
    await waitFor(() => expect(number.getAttribute("aria-invalid")).toBe("true"))
    const message = document.getElementById(number.getAttribute("aria-describedby") ?? "")
    expect(message?.textContent).toBe("The number is taken.")
    expect(screen.getByRole("alert").textContent).toBe("The period is closed.")
    await userEvent.type(number, "2")
    expect(number.getAttribute("aria-invalid")).toBe("false")
  })

  it("has no accessibility violations, also with errors shown", async () => {
    const {client} = fakeClient()
    const {wrapper} = providers()
    const {container} = render(<CreateInvoice client={client}/>, {wrapper})
    expect(await violations(container)).toEqual([])
    await userEvent.click(screen.getByRole("button", {name: "Create"}))
    await waitFor(() => expect(screen.getByLabelText(/Number/).getAttribute("aria-invalid")).toBe("true"))
    expect(await violations(container)).toEqual([])
  })
})

describe("DecisionDialog", () => {
  it("asks the server's question with its options and sends the answer", async () => {
    const {client, calls} = fakeClient(async (_method, params) => {
      if (params.decisions === undefined) {
        throw Object.assign(new Error("An invoice with this number exists."), {status: 409, kind: "decision_required", code: "invoice.duplicate"})
      }
      return {lines: 1, previewFingerprint: null}
    })
    const decidingClient = {
      ...client,
      decisionQuestion: (_method: never, error: unknown) => ({
        code: (error as { code: string }).code,
        message: (error as Error).message,
        options: ["keep", "replace"],
        perItem: false,
        data: undefined,
      }),
    }
    function Import() {
      const command = useCommand(decidingClient, "invoices.import")
      return (
        <>
          <button onClick={() => void command.submit({file: "f"})}>Import</button>
          <DecisionDialog command={command}/>
        </>
      )
    }
    const {wrapper} = providers()
    render(<Import/>, {wrapper})
    await userEvent.click(screen.getByRole("button", {name: "Import"}))
    const dialog = await screen.findByRole("dialog")
    expect(dialog.textContent).toContain("An invoice with this number exists.")
    await userEvent.click(screen.getByRole("button", {name: "replace"}))
    await waitFor(() => expect(calls.at(-1)?.params).toEqual({file: "f", decisions: [{code: "invoice.duplicate", option: "replace"}]}))
    await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull())
  })
})

describe("PreviewDialog", () => {
  it("shows the previewed outcome and applies it with its fingerprint", async () => {
    const {client, calls} = fakeClient(async (_method, params) => ({lines: 12, previewFingerprint: params.preview ? "fp" : "fp"}))
    function Import() {
      const command = useCommand(client, "invoices.import", {preview: true})
      return (
        <>
          <button onClick={() => void command.submit({file: "f"})}>Check</button>
          <PreviewDialog command={command}>{(outcome) => <p>{outcome.lines} lines</p>}</PreviewDialog>
          <p>{command.status}</p>
        </>
      )
    }
    const {wrapper} = providers()
    render(<Import/>, {wrapper})
    await userEvent.click(screen.getByRole("button", {name: "Check"}))
    expect(await screen.findByText("12 lines")).toBeTruthy()
    await userEvent.click(screen.getByRole("button", {name: "Apply"}))
    await waitFor(() => expect(screen.getByText("succeeded")).toBeTruthy())
    expect(calls.at(-1)?.params).toEqual({file: "f", preview: false, previewFingerprint: "fp"})
  })

  it("says so when the outcome changed before the commit", async () => {
    const {client} = fakeClient(async (_method, params) => {
      if (params.preview) return {lines: 12, previewFingerprint: "a"}
      throw Object.assign(new Error("Changed"), {status: 409, kind: "conflict", code: "preview.changed", data: {lines: 13, previewFingerprint: "b"}})
    })
    function Import() {
      const command = useCommand(client, "invoices.import", {preview: true})
      return (
        <>
          <button onClick={() => void command.submit({file: "f"})}>Check</button>
          <PreviewDialog command={command}>{(outcome) => <p>{outcome.lines} lines</p>}</PreviewDialog>
        </>
      )
    }
    const {wrapper} = providers()
    render(<Import/>, {wrapper})
    await userEvent.click(screen.getByRole("button", {name: "Check"}))
    await userEvent.click(await screen.findByRole("button", {name: "Apply"}))
    expect(await screen.findByText("13 lines")).toBeTruthy()
    expect(screen.getByRole("status").textContent).toContain("The outcome changed")
  })
})

describe("confirmation", () => {
  function host() {
    const handle: { confirm?: (request: Parameters<ReturnType<typeof useConfirmDialog>["confirm"]>[0]) => Promise<boolean> } = {}
    function Host() {
      const {confirm, dialog} = useConfirmDialog()
      handle.confirm = confirm
      return <>{dialog}</>
    }
    return {Host, handle}
  }

  it("resolves the shell's confirm with the person's answer", async () => {
    const {wrapper} = providers()
    const {Host, handle} = host()
    render(<Host/>, {wrapper})
    let answer: Promise<boolean> | undefined
    act(() => {
      answer = handle.confirm?.({title: "Void the invoice?", destructive: true})
    })
    const dialog = await screen.findByRole("alertdialog")
    expect(dialog.textContent).toContain("This cannot be undone.")
    await userEvent.click(screen.getByRole("button", {name: "Confirm"}))
    expect(await answer).toBe(true)
  })

  it("resolves false when the person cancels with Escape", async () => {
    const {wrapper} = providers()
    const {Host, handle} = host()
    render(<Host/>, {wrapper})
    let answer: Promise<boolean> | undefined
    act(() => {
      answer = handle.confirm?.({})
    })
    await screen.findByRole("alertdialog")
    await userEvent.keyboard("{Escape}")
    expect(await answer).toBe(false)
  })
})

describe("ErrorState", () => {
  it.each([
    [404, "not_found", "Not found"],
    [403, "forbidden", "Not allowed"],
    [401, "unauthorized", "Signed out"],
  ])("titles the status %i by its kind", (status, code, title) => {
    const {wrapper} = providers()
    render(<ErrorState error={Object.assign(new Error("x"), {status, code})} onRetry={() => {}}/>, {wrapper})
    expect(screen.getByRole("alert").textContent).toContain(title)
    expect(screen.queryByRole("button")).toBeNull()
  })

  it("shows a business rule's own message", () => {
    const {wrapper} = providers()
    render(<ErrorState error={Object.assign(new Error("The period is closed."), {status: 422, kind: "business_rule", code: "period.closed"})}/>, {wrapper})
    expect(screen.getByRole("alert").textContent).toContain("The period is closed.")
  })
})
