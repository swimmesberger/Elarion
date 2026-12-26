import {describe, expect, it, vi} from "vitest"
import {fireEvent, render, screen} from "@testing-library/react"
import {userEvent} from "@testing-library/user-event"
import {createLabels} from "@swimmesberger/elarion-ui-headless"
import {GatedButton} from "../src/index.js"
import {providers, violations} from "./harness.js"

const REFUSED = {allowed: false, reason: "permission", missing: "invoices.void"} as const
const ALLOWED = {allowed: true, serverChecks: false} as const
const SENTENCE = "You lack the permission invoices.void."
const wrapper = () => providers().wrapper
const button = () => screen.getByRole("button", {name: "Void"})

describe("GatedButton", () => {
  it("is an ordinary button for a caller who may", async () => {
    const onClick = vi.fn()
    render(<GatedButton gate={ALLOWED} onClick={onClick}>Void</GatedButton>, {wrapper: wrapper()})
    expect(button().hasAttribute("aria-disabled")).toBe(false)
    await userEvent.click(button())
    expect(onClick).toHaveBeenCalledOnce()
  })

  it("stays in place, closed and described, and does nothing by mouse, key or form", async () => {
    const onClick = vi.fn()
    const onSubmit = vi.fn((event: {preventDefault(): void}) => event.preventDefault())
    render(<form onSubmit={onSubmit}><GatedButton gate={REFUSED} type="submit" onClick={onClick}>Void</GatedButton></form>, {wrapper: wrapper()})
    expect(button().getAttribute("aria-disabled")).toBe("true")
    expect(document.getElementById(button().getAttribute("aria-describedby")!)!.textContent).toBe(SENTENCE)
    await userEvent.click(button())
    await userEvent.keyboard("{Enter} ")
    expect(onClick).not.toHaveBeenCalled()
    expect(onSubmit).not.toHaveBeenCalled()
  })

  it("shows the reason on focus, and Escape closes it", async () => {
    render(<GatedButton gate={REFUSED}>Void</GatedButton>, {wrapper: wrapper()})
    expect(screen.queryByRole("tooltip")).toBeNull()
    await userEvent.tab()
    expect(document.activeElement).toBe(button())
    expect(screen.getByRole("tooltip").textContent).toBe(SENTENCE)
    await userEvent.keyboard("{Escape}")
    expect(screen.queryByRole("tooltip")).toBeNull()
  })

  it("shows the reason to a pointer, and to a finger that taps", async () => {
    render(<GatedButton gate={REFUSED}>Void</GatedButton>, {wrapper: wrapper()})
    await userEvent.hover(button())
    expect(screen.getByRole("tooltip")).toBeTruthy()
    await userEvent.unhover(button())
    expect(screen.queryByRole("tooltip")).toBeNull()
    fireEvent.pointerDown(button(), {pointerType: "touch"})
    fireEvent.click(button())
    expect(screen.getByRole("tooltip")).toBeTruthy()
  })

  it("names the permission by its label", () => {
    const labels = createLabels({messages: {"permission.invoices.void": "Invoices: Void"}})
    render(<GatedButton gate={REFUSED}>Void</GatedButton>, {wrapper: providers({labels}).wrapper})
    expect(document.getElementById(button().getAttribute("aria-describedby")!)!.textContent).toBe("You lack the permission Invoices: Void.")
  })

  it("says the page's own refusal, after a missing permission", () => {
    const {rerender} = render(<GatedButton gate={ALLOWED} refusal="It was paid.">Void</GatedButton>, {wrapper: wrapper()})
    const reason = () => document.getElementById(button().getAttribute("aria-describedby")!)!.textContent
    expect(reason()).toBe("It was paid.")
    rerender(<GatedButton gate={REFUSED} refusal="It was paid.">Void</GatedButton>)
    expect(reason()).toBe(SENTENCE)
  })

  it("has no accessibility violations", async () => {
    const {container} = render(<GatedButton gate={REFUSED}>Void</GatedButton>, {wrapper: wrapper()})
    expect(await violations(container)).toEqual([])
  })
})
