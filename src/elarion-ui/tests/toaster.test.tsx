import {afterEach, beforeEach, describe, expect, it, vi} from "vitest"
import {act, fireEvent, render, screen} from "@testing-library/react"
import type {ShellNotification} from "@swimmesberger/elarion-ui-headless/react"
import {Dialog, DialogContent, DialogTitle, useToaster} from "../src/index.js"
import {providers, violations} from "./harness.js"

let notify!: (notification: ShellNotification) => void
const identities = new Set<unknown>()

function App({children}: {readonly children?: React.ReactNode}) {
  const toaster = useToaster()
  notify = toaster.notify
  identities.add(toaster.notify)
  return <>{children}{toaster.toaster}</>
}

const shown = () => [...document.querySelectorAll<HTMLElement>("[data-slot=toast]")]
const send = (notification: ShellNotification) => act(() => notify(notification))
const pass = (time: number) => act(() => void vi.advanceTimersByTime(time))

describe("useToaster", () => {
  beforeEach(() => {
    vi.useFakeTimers()
    identities.clear()
  })
  afterEach(() => vi.useRealTimers())

  it.each([["success", "success"], ["error", "destructive"], ["info", "default"], ["warning", "warning"]] as const)(
    "shows a notification of the kind %s as %s", (kind, variant) => {
      render(<App/>, {wrapper: providers().wrapper})
      send({kind, title: "Saved", description: "All of it."})
      expect(shown()).toHaveLength(1)
      expect(shown()[0]!.textContent).toContain("SavedAll of it.")
      expect(shown()[0]!.querySelector("[data-slot=alert]")!.getAttribute("data-variant")).toBe(variant)
    }
  )

  it("is heard: an error at once, another at the next pause", () => {
    render(<App/>, {wrapper: providers().wrapper})
    send({kind: "error", title: "Not saved"})
    pass(100)
    expect(document.querySelector("[aria-live=assertive]")!.textContent).toContain("Not saved")
    send({kind: "success", title: "Saved"})
    pass(100)
    expect(document.querySelector("[aria-live=polite]")!.textContent).toContain("Saved")
  })

  it("goes after some seconds, an error later", () => {
    render(<App/>, {wrapper: providers().wrapper})
    send({kind: "success", title: "Saved"})
    send({kind: "error", title: "Not saved"})
    pass(5_100)
    expect(shown().map((toast) => toast.textContent)).toEqual([expect.stringContaining("Not saved")])
    pass(7_000)
    expect(shown()).toHaveLength(0)
  })

  it("stands still while the pointer is on it", () => {
    render(<App/>, {wrapper: providers().wrapper})
    send({kind: "success", title: "Saved"})
    const region = screen.getByRole("region")
    fireEvent.pointerMove(region)
    pass(20_000)
    expect(shown()).toHaveLength(1)
    fireEvent.pointerLeave(region)
    pass(5_100)
    expect(shown()).toHaveLength(0)
  })

  it("is closed with its button", () => {
    render(<App/>, {wrapper: providers().wrapper})
    send({kind: "success", title: "Saved"})
    fireEvent.click(screen.getByRole("button", {name: "Dismiss"}))
    expect(shown()).toHaveLength(0)
  })

  it("shows the newest three, and the same one once", () => {
    render(<App/>, {wrapper: providers().wrapper})
    for (const title of ["One", "Two", "Three", "Four", "Three"]) send({kind: "info", title})
    expect(shown().map((toast) => toast.querySelector("[data-slot=alert]")!.textContent)).toEqual([
      expect.stringContaining("Two"), expect.stringContaining("Four"), expect.stringContaining("Three"),
    ])
  })

  it("keeps the identity of notify, so the shell is built once", () => {
    const {rerender} = render(<App/>, {wrapper: providers().wrapper})
    rerender(<App/>)
    send({kind: "info", title: "One"})
    expect(identities.size).toBe(1)
  })

  it("is closed above an open dialog, which stays open", () => {
    const onOpenChange = vi.fn()
    render(<App><Dialog open onOpenChange={onOpenChange}><DialogContent aria-describedby={undefined}><DialogTitle>Edit</DialogTitle></DialogContent></Dialog></App>, {wrapper: providers().wrapper})
    send({kind: "info", title: "One"})
    pass(100)
    const close = shown()[0]!.querySelector("button")!
    fireEvent.pointerDown(close, {button: 0, pointerType: "mouse"})
    fireEvent.click(close)
    expect(shown()).toHaveLength(0)
    expect(onOpenChange).not.toHaveBeenCalled()
    expect(screen.getByRole("dialog")).toBeTruthy()
  })

  it("has no accessibility violations", async () => {
    vi.useRealTimers()
    const {baseElement} = render(<App><main><h1>Page</h1></main></App>, {wrapper: providers().wrapper})
    send({kind: "error", title: "Not saved"})
    expect((await violations(baseElement)).filter((text) => !text.startsWith("region"))).toEqual([])
  })
})
