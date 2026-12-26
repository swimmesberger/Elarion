import {afterEach, beforeEach, describe, expect, it, vi} from "vitest"
import {render, screen, waitFor} from "@testing-library/react"
import {userEvent} from "@testing-library/user-event"
import {createLabels} from "@swimmesberger/elarion-ui-headless"
import {Button, CopyButton, Dialog, DialogContent, DialogTitle, DialogTrigger, ErrorState, copyText} from "../src/index.js"
import {providers, violations} from "./harness.js"

/** What `document.execCommand("copy")` saw: the selected text, and the dialog the field was in. */
interface Command {
  readonly text: string
  readonly dialog: Element | null
}

let commands: Command[]

/** A page without `https`: no clipboard for scripts, only the copy command. */
function plainHttp(works = true) {
  vi.stubGlobal("navigator", Object.create(navigator, {clipboard: {value: undefined}}))
  document.execCommand = ((command: string) => {
    const field = document.activeElement
    if (command === "copy" && field instanceof HTMLTextAreaElement) {
      commands.push({text: field.value.slice(field.selectionStart, field.selectionEnd), dialog: field.closest("[role=dialog]")})
    }
    return works
  }) as typeof document.execCommand
}

beforeEach(() => {
  commands = []
})

afterEach(() => {
  vi.unstubAllGlobals()
  delete (document as Partial<Document>).execCommand
})

const button = () => screen.getByRole("button")

describe("CopyButton", () => {
  it("is named by what it copies, or by its visible label", () => {
    const {rerender} = render(<CopyButton text="sha256:1" what="the digest"/>, {wrapper: providers().wrapper})
    expect(screen.getByRole("button", {name: "Copy the digest"})).toBeTruthy()
    rerender(<CopyButton text="sha256:1" what="the digest" label="Copy digest"/>)
    expect(screen.getByRole("button", {name: "Copy digest"}).textContent).toBe("Copy digest")
  })

  it.each(["{Enter}", " "])("copies from the keyboard with %j and says so for a moment", async (key) => {
    const user = userEvent.setup()
    const onCopied = vi.fn()
    render(<CopyButton text="sha256:1" what="the digest" onCopied={onCopied}/>, {wrapper: providers().wrapper})
    expect(screen.getByRole("status").textContent).toBe("")
    await user.tab()
    await user.keyboard(key)
    await waitFor(() => expect(screen.getByRole("status").textContent).toBe("Copied"))
    expect(await navigator.clipboard.readText()).toBe("sha256:1")
    expect(onCopied).toHaveBeenCalledWith(true)
    expect(button().getAttribute("data-state")).toBe("copied")
    expect(screen.getByRole("button", {name: "Copy the digest"})).toBe(document.activeElement)
    await waitFor(() => expect(button().getAttribute("data-state")).toBe("idle"), {timeout: 3_000})
    expect(screen.getByRole("status").textContent).toBe("")
  })

  it("keeps its live region outside of the button, whose content assistive technology flattens", () => {
    render(<CopyButton text="x" what="the text"/>, {wrapper: providers().wrapper})
    expect(button().contains(screen.getByRole("status"))).toBe(false)
  })

  it("copies on a page without https and gives the focus back", async () => {
    const user = userEvent.setup()
    plainHttp()
    const {container} = render(<CopyButton text={"line 1\nline 2"} what="the text"/>, {wrapper: providers().wrapper})
    await user.click(button())
    await waitFor(() => expect(screen.getByRole("status").textContent).toBe("Copied"))
    expect(commands.map((command) => command.text)).toEqual(["line 1\nline 2"])
    expect(container.querySelector("textarea")).toBeNull()
    expect(document.activeElement).toBe(button())
  })

  it("copies in a dialog that keeps the focus, without https", async () => {
    const user = userEvent.setup()
    plainHttp()
    render(
      <Dialog>
        <DialogTrigger asChild><Button>Open</Button></DialogTrigger>
        <DialogContent aria-describedby={undefined}>
          <DialogTitle>Token</DialogTitle>
          <CopyButton text="secret" what="the token"/>
        </DialogContent>
      </Dialog>,
      {wrapper: providers().wrapper}
    )
    await user.click(button())
    const copy = await screen.findByRole("button", {name: "Copy the token"})
    await user.click(copy)
    await waitFor(() => expect(commands).toHaveLength(1))
    expect(commands[0]?.text).toBe("secret")
    expect(commands[0]?.dialog === screen.getByRole("dialog")).toBe(true)
    expect(document.activeElement).toBe(copy)
  })

  it("uses the copy command when the browser refuses its clipboard", async () => {
    const user = userEvent.setup()
    plainHttp()
    vi.stubGlobal("navigator", Object.create(navigator, {clipboard: {value: {writeText: () => Promise.reject(new Error("denied"))}}}))
    render(<CopyButton text="x" what="the text"/>, {wrapper: providers().wrapper})
    await user.click(button())
    await waitFor(() => expect(button().getAttribute("data-state")).toBe("copied"))
    expect(commands).toHaveLength(1)
  })

  it("says that it failed and what to do instead", async () => {
    const user = userEvent.setup()
    plainHttp(false)
    const onCopied = vi.fn()
    render(<CopyButton text="x" what="the text" onCopied={onCopied}/>, {wrapper: providers().wrapper})
    await user.click(button())
    await waitFor(() => expect(screen.getByRole("status").textContent).toBe("Copying failed. Select the text and copy it by hand."))
    expect(button().getAttribute("data-state")).toBe("failed")
    expect(button().getAttribute("title")).toContain("copy it by hand")
    expect(onCopied).toHaveBeenCalledWith(false)
  })

  it("takes its texts from the labels", () => {
    const labels = createLabels({messages: {"elarion.copy.action": "{what} kopieren", "packages.digest": "Prüfsumme"}})
    render(<CopyButton text="x" what="packages.digest"/>, {wrapper: providers({labels}).wrapper})
    expect(screen.getByRole("button", {name: "Prüfsumme kopieren"})).toBeTruthy()
  })

  it("has no accessibility violations", async () => {
    const {container} = render(<><CopyButton text="x" what="the text"/><CopyButton text="x" what="the text" label="Copy all"/></>, {wrapper: providers().wrapper})
    expect(await violations(container)).toEqual([])
  })
})

describe("copyText", () => {
  it("resolves false when the browser has no way to copy", async () => {
    plainHttp()
    document.execCommand = () => {
      throw new Error("not supported")
    }
    expect(await copyText("x")).toBe(false)
    expect(document.querySelector("textarea")).toBeNull()
  })
})

describe("ErrorState", () => {
  it("copies the support reference", async () => {
    const user = userEvent.setup()
    const error = Object.assign(new Error("x"), {status: 500, kind: "internal", code: "internal", reference: "ref-1"})
    render(<ErrorState error={error}/>, {wrapper: providers().wrapper})
    expect(screen.getByRole("alert").textContent).toContain("Reference: ref-1")
    await user.click(screen.getByRole("button", {name: "Copy the reference"}))
    await waitFor(async () => expect(await navigator.clipboard.readText()).toBe("ref-1"))
  })
})
