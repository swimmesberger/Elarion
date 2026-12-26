import {useState, type ReactNode} from "react"
import {describe, expect, it, vi} from "vitest"
import {act, render, screen, waitFor} from "@testing-library/react"
import {userEvent} from "@testing-library/user-event"
import {useCommand, type Shell} from "@swimmesberger/elarion-ui-headless/react"
import {
  ConfirmDialog,
  DecisionDialog,
  Input,
  useConfirmDialog,
  type ConfirmDialogProps,
  type ConfirmDialogRequest,
} from "../src/index.js"
import {fakeClient, providers, violations} from "./harness.js"

/** A promise the test settles. */
function deferred() {
  let resolve!: (value?: unknown) => void
  let reject!: (reason: unknown) => void
  const promise = new Promise<unknown>((onResolve, onReject) => {
    resolve = onResolve
    reject = onReject
  })
  return {promise, resolve, reject}
}

function Page({request = {title: "Delete it?", confirmLabel: "Delete", destructive: true}, children, ...props}: {
  readonly request?: ConfirmDialogRequest
  readonly children?: ReactNode
} & Pick<ConfirmDialogProps, "onConfirm" | "confirmDisabled">) {
  const [open, setOpen] = useState(false)
  return (
    <>
      <button onClick={() => setOpen(true)}>Ask</button>
      {children}
      <ConfirmDialog open={open} onOpenChange={setOpen} request={request} {...props}/>
    </>
  )
}

async function ask(page: ReactNode, shell: Partial<Shell> = {}) {
  const user = userEvent.setup()
  const view = render(page, {wrapper: providers(shell).wrapper})
  await user.click(screen.getByRole("button", {name: "Ask"}))
  await screen.findByRole("alertdialog")
  return {user, ...view}
}

const confirmButton = () => screen.getByRole<HTMLButtonElement>("button", {name: "Delete"})
const cancelButton = () => screen.getByRole<HTMLButtonElement>("button", {name: "Cancel"})
const isOpen = () => screen.queryByRole("alertdialog") !== null

const conflict = () => Object.assign(new Error("Somebody still uses it."), {status: 409, kind: "conflict", code: "in_use"})

describe("ConfirmDialog", () => {
  it("starts on Cancel, runs the action from the keyboard and gives the focus back", async () => {
    const onConfirm = vi.fn()
    const {user} = await ask(<Page onConfirm={onConfirm}/>)
    expect(document.activeElement).toBe(cancelButton())
    await user.tab()
    await user.keyboard("{Enter}")
    expect(onConfirm).toHaveBeenCalledTimes(1)
    expect(isOpen()).toBe(false)
    await waitFor(() => expect(document.activeElement).toBe(screen.getByRole("button", {name: "Ask"})))
  })

  it("gives the focus back when the person cancels", async () => {
    const onConfirm = vi.fn()
    const {user} = await ask(<Page onConfirm={onConfirm}/>)
    await user.keyboard("{Escape}")
    expect(isOpen()).toBe(false)
    expect(onConfirm).not.toHaveBeenCalled()
    await waitFor(() => expect(document.activeElement).toBe(screen.getByRole("button", {name: "Ask"})))
  })

  it("stays open and blocked while the action runs, says so, and closes on success", async () => {
    const action = deferred()
    const onConfirm = vi.fn(() => action.promise)
    const {user} = await ask(<Page onConfirm={onConfirm}/>)
    await user.click(confirmButton())
    expect(screen.getByRole("status").textContent).toBe("Working…")
    expect(cancelButton().disabled).toBe(true)
    expect(confirmButton().getAttribute("aria-disabled")).toBe("true")
    expect(document.activeElement).toBe(confirmButton())
    await user.keyboard("{Enter}{Escape}")
    expect(isOpen()).toBe(true)
    expect(onConfirm).toHaveBeenCalledTimes(1)
    await act(async () => action.resolve())
    expect(isOpen()).toBe(false)
  })

  it("shows the error by its kind, stays open, and can be confirmed again or cancelled", async () => {
    const onConfirm = vi.fn(() => Promise.reject(conflict()))
    const {user} = await ask(<Page onConfirm={onConfirm}/>)
    await user.click(confirmButton())
    expect((await screen.findByRole("alert")).textContent).toContain("Somebody still uses it.")
    expect(screen.getByRole("status").textContent).toBe("")
    expect(await violations(screen.getByRole("alertdialog"))).toEqual([])
    await user.keyboard("{Enter}")
    await waitFor(() => expect(onConfirm).toHaveBeenCalledTimes(2))
    await screen.findByRole("alert")
    await user.click(cancelButton())
    expect(isOpen()).toBe(false)
    await user.click(screen.getByRole("button", {name: "Ask"}))
    expect(screen.queryByRole("alert")).toBeNull()
  })

  it("reads the outcome of a command's submit, which does not reject", async () => {
    let fails = true
    const {client} = fakeClient(async () => {
      if (fails) throw conflict()
      return {id: "a"}
    })
    function Void() {
      const command = useCommand(client, "invoices.void", {notifyErrors: false})
      return <Page onConfirm={() => command.submit({id: "a"})}/>
    }
    const {user} = await ask(<Void/>)
    await user.click(confirmButton())
    expect((await screen.findByRole("alert")).textContent).toContain("Somebody still uses it.")
    fails = false
    await user.click(confirmButton())
    await waitFor(() => expect(isOpen()).toBe(false))
  })

  it("stays open without an error when the person declines the action's decision", async () => {
    const {client} = fakeClient(async () => {
      throw Object.assign(new Error("Also the drafts?"), {status: 409, kind: "decision_required", code: "drafts"})
    })
    function Void() {
      const command = useCommand(client, "invoices.void")
      return <Page onConfirm={() => command.submit({id: "a"})}><DecisionDialog command={command}/></Page>
    }
    const {user} = await ask(<Void/>)
    await user.click(confirmButton())
    await screen.findByText("Also the drafts?")
    await user.keyboard("{Escape}")
    await waitFor(() => expect(screen.queryByText("Also the drafts?")).toBeNull())
    expect(isOpen()).toBe(true)
    expect(screen.queryByRole("alert")).toBeNull()
    expect(cancelButton().disabled).toBe(false)
  })

  it("closes for a result that only looks like an outcome", async () => {
    const {user} = await ask(<Page onConfirm={async () => ({id: "a", status: "cancelled"})}/>)
    await user.click(confirmButton())
    await waitFor(() => expect(isOpen()).toBe(false))
  })

  it("cannot be confirmed while the page holds it back, and can be cancelled", async () => {
    const onConfirm = vi.fn()
    const {user} = await ask(<Page onConfirm={onConfirm} confirmDisabled/>)
    expect(confirmButton().disabled).toBe(true)
    await user.click(cancelButton())
    expect(isOpen()).toBe(false)
    expect(onConfirm).not.toHaveBeenCalled()
  })

  it("asks for a text to be typed, and Enter then confirms", async () => {
    const onConfirm = vi.fn()
    const {user} = await ask(<Page onConfirm={onConfirm} request={{title: "Delete it?", confirmLabel: "Delete", requiredText: "left-pad"}}/>)
    const input = screen.getByRole("textbox", {name: "Type left-pad to confirm"})
    await user.type(input, "left-pa{Enter}")
    expect(confirmButton().disabled).toBe(true)
    expect(onConfirm).not.toHaveBeenCalled()
    await user.type(input, "d")
    expect(confirmButton().disabled).toBe(false)
    expect(await violations(screen.getByRole("alertdialog"))).toEqual([])
    await user.type(input, "{Enter}")
    expect(onConfirm).toHaveBeenCalledTimes(1)
    await user.click(screen.getByRole("button", {name: "Ask"}))
    expect(screen.getByRole<HTMLInputElement>("textbox").value).toBe("")
  })

  it("describes itself with a rich description and keeps the content out of it", async () => {
    await ask(
      <Page
        onConfirm={() => {}}
        request={{
          title: "Delete it?",
          description: <><p>Every <strong>version</strong> goes.</p><p>Installs fail.</p></>,
          content: <label><input type="checkbox"/>Also the files</label>,
        }}
      />
    )
    const dialog = screen.getByRole("alertdialog", {name: "Delete it?"})
    const description = document.getElementById(dialog.getAttribute("aria-describedby") ?? "")
    expect(description?.textContent).toBe("Every version goes.Installs fail.")
    expect(dialog.contains(screen.getByRole("checkbox", {name: "Also the files"}))).toBe(true)
    expect(await violations(dialog)).toEqual([])
  })

  it("does not submit a form it is rendered in", async () => {
    const onSubmit = vi.fn((event: { preventDefault(): void }) => event.preventDefault())
    const onConfirm = vi.fn()
    const {user} = await ask(
      <form onSubmit={onSubmit}>
        <Page onConfirm={onConfirm} request={{confirmLabel: "Delete", content: <Input aria-label="Reason"/>}}/>
      </form>
    )
    onSubmit.mockClear()
    await user.type(screen.getByRole("textbox", {name: "Reason"}), "old{Enter}")
    expect(onConfirm).toHaveBeenCalledTimes(1)
    expect(onSubmit).not.toHaveBeenCalled()
  })

  it("leaves a dialog alone that the page closed and opened again while the action ran", async () => {
    const action = deferred()
    const onOpenChange = vi.fn()
    const dialog = (open: boolean) => <ConfirmDialog open={open} onOpenChange={onOpenChange} request={{confirmLabel: "Delete"}} onConfirm={() => action.promise}/>
    const {rerender} = render(dialog(true), {wrapper: providers().wrapper})
    await userEvent.click(confirmButton())
    rerender(dialog(false))
    rerender(dialog(true))
    await act(async () => action.reject(conflict()))
    expect(onOpenChange).not.toHaveBeenCalled()
    expect(screen.queryByRole("alert")).toBeNull()
    await userEvent.click(cancelButton())
    expect(onOpenChange).toHaveBeenCalledWith(false)
  })
})

describe("useConfirmDialog", () => {
  function host() {
    const handle = {} as { confirm: ReturnType<typeof useConfirmDialog>["confirm"] }
    function Host() {
      const {confirm, dialog} = useConfirmDialog()
      handle.confirm = confirm
      return <>{dialog}</>
    }
    render(<Host/>, {wrapper: providers().wrapper})
    return (request: ConfirmDialogRequest, action?: () => unknown) => {
      let answer!: Promise<boolean>
      act(() => {
        answer = handle.confirm({confirmLabel: "Delete", ...request}, action)
      })
      return answer
    }
  }

  it("runs the action before it closes and resolves true", async () => {
    const confirm = host()
    const action = deferred()
    const answered = vi.fn()
    void confirm({title: "Delete it?"}, () => action.promise).then(answered)
    await userEvent.click(confirmButton())
    expect(isOpen()).toBe(true)
    expect(answered).not.toHaveBeenCalled()
    await act(async () => action.resolve())
    expect(answered).toHaveBeenCalledWith(true)
    expect(isOpen()).toBe(false)
  })

  it("resolves false when the person gives up after a failure", async () => {
    const confirm = host()
    const answer = confirm({}, () => Promise.reject(conflict()))
    await userEvent.click(confirmButton())
    await screen.findByRole("alert")
    await userEvent.click(cancelButton())
    expect(await answer).toBe(false)
  })

  it("declines the open question for the next one, which starts afresh", async () => {
    const confirm = host()
    const first = confirm({title: "First?", requiredText: "one"})
    await userEvent.type(screen.getByRole("textbox"), "one")
    const second = confirm({title: "Second?", requiredText: "two"})
    expect(await first).toBe(false)
    expect(screen.getByRole("alertdialog", {name: "Second?"})).toBeTruthy()
    expect(screen.getByRole<HTMLInputElement>("textbox").value).toBe("")
    await userEvent.click(cancelButton())
    expect(await second).toBe(false)
  })

  it("declines a question while an action runs", async () => {
    const confirm = host()
    const action = deferred()
    const first = confirm({title: "First?"}, () => action.promise)
    await userEvent.click(confirmButton())
    expect(await confirm({title: "Second?"})).toBe(false)
    expect(screen.getByRole("alertdialog", {name: "First?"})).toBeTruthy()
    await act(async () => action.resolve())
    expect(await first).toBe(true)
  })

  it("is the shell's confirm", async () => {
    function Shell() {
      const {confirm, dialog} = useConfirmDialog()
      const shell: Pick<Shell, "confirm"> = {confirm}
      return <><button onClick={() => void shell.confirm({title: "Void it?"})}>Ask</button>{dialog}</>
    }
    await ask(<Shell/>)
    expect(screen.getByRole("alertdialog", {name: "Void it?"})).toBeTruthy()
  })
})

describe("DecisionDialog per item", () => {
  it("asks each item in a named group and sends an option per item", async () => {
    const {client, calls} = fakeClient(async (_method, params) => {
      if (params.decisions === undefined) throw Object.assign(new Error("Two lines exist."), {status: 409, kind: "decision_required", code: "lines"})
      return {lines: 2, previewFingerprint: null}
    })
    const deciding = {
      ...client,
      decisionQuestion: () => ({code: "lines", message: "Two lines exist.", options: ["keep", "replace"], perItem: true, data: undefined}),
    }
    function Import() {
      const command = useCommand(deciding, "invoices.import")
      return (
        <>
          <button onClick={() => void command.submit({file: "f"})}>Import</button>
          <DecisionDialog command={command} items={() => [{key: "line 1", label: "First line"}, {key: "line 2", label: "Second line"}]}/>
        </>
      )
    }
    const user = userEvent.setup()
    render(<Import/>, {wrapper: providers().wrapper})
    await user.click(screen.getByRole("button", {name: "Import"}))
    const second = await screen.findByRole("radiogroup", {name: "Second line"})
    expect(screen.getAllByRole<HTMLInputElement>("radio", {name: "keep"}).every((radio) => radio.checked)).toBe(true)
    expect(await violations(screen.getByRole("dialog"))).toEqual([])
    second.querySelector<HTMLInputElement>("input:checked")?.focus()
    await user.keyboard("{ArrowRight}")
    await user.click(screen.getByRole("button", {name: "Confirm"}))
    await waitFor(() => expect(calls.at(-1)?.params.decisions).toEqual([
      {code: "lines", item: "line 1", option: "keep"},
      {code: "lines", item: "line 2", option: "replace"},
    ]))
  })
})
