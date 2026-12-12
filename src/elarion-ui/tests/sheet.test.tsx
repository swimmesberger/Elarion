import {describe, expect, it} from "vitest"
import {render, screen, waitFor} from "@testing-library/react"
import {userEvent} from "@testing-library/user-event"
import {Button, Sheet, SheetContent, SheetDescription, SheetHeader, SheetTitle, SheetTrigger} from "../src/index.js"
import {providers, violations} from "./harness.js"

function Panel({side}: { readonly side?: "top" | "right" | "bottom" | "left" }) {
  return (
    <Sheet>
      <SheetTrigger asChild><Button>Filters</Button></SheetTrigger>
      <SheetContent side={side}>
        <SheetHeader>
          <SheetTitle>Filter bookings</SheetTitle>
          <SheetDescription>Narrow the list.</SheetDescription>
        </SheetHeader>
        <input aria-label="Worker"/>
      </SheetContent>
    </Sheet>
  )
}

describe("A sheet for a module's own panels", () => {
  it("opens at the side it names, labelled by its title, with the focus inside", async () => {
    const {wrapper} = providers()
    render(<Panel side="right"/>, {wrapper})
    await userEvent.click(screen.getByRole("button", {name: "Filters"}))
    const dialog = screen.getByRole("dialog", {name: "Filter bookings"})
    expect(dialog.getAttribute("data-side")).toBe("right")
    expect(dialog.contains(document.activeElement)).toBe(true)
  })

  it("keeps the focus inside while open", async () => {
    const {wrapper} = providers()
    render(<Panel/>, {wrapper})
    await userEvent.click(screen.getByRole("button", {name: "Filters"}))
    const dialog = screen.getByRole("dialog")
    for (let index = 0; index < 4; index++) {
      await userEvent.tab()
      expect(dialog.contains(document.activeElement)).toBe(true)
    }
  })

  it("closes on Escape and returns the focus to its trigger", async () => {
    const {wrapper} = providers()
    render(<Panel side="left"/>, {wrapper})
    await userEvent.click(screen.getByRole("button", {name: "Filters"}))
    await userEvent.keyboard("{Escape}")
    await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull())
    expect(document.activeElement).toBe(screen.getByRole("button", {name: "Filters"}))
  })

  it("closes with its close button, named by the labels", async () => {
    const {wrapper} = providers()
    render(<Panel side="bottom"/>, {wrapper})
    await userEvent.click(screen.getByRole("button", {name: "Filters"}))
    await userEvent.click(screen.getByRole("button", {name: "Close"}))
    await waitFor(() => expect(screen.queryByRole("dialog")).toBeNull())
  })

  it("has no accessibility violations while open", async () => {
    const {wrapper} = providers()
    render(<Panel/>, {wrapper})
    await userEvent.click(screen.getByRole("button", {name: "Filters"}))
    expect(await violations(screen.getByRole("dialog"))).toEqual([])
  })
})
