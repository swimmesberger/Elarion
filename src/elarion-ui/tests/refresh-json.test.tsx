// The button that reads a page again, and a JSON value a person has to read.
import {describe, expect, it, vi} from "vitest"
import {render, screen} from "@testing-library/react"
import {userEvent} from "@testing-library/user-event"
import {JsonBlock, RefreshButton} from "../src/index.js"
import {providers} from "./harness.js"

describe("RefreshButton", () => {
  it("reads again, and waits while the page is read", async () => {
    const onClick = vi.fn()
    const {rerender} = render(<RefreshButton fetching={false} onClick={onClick}/>, {wrapper: providers().wrapper})
    await userEvent.click(screen.getByRole("button", {name: "Refresh"}))
    expect(onClick).toHaveBeenCalledOnce()

    rerender(<RefreshButton fetching onClick={onClick}/>)
    await userEvent.click(screen.getByRole("button", {name: "Refresh"}))
    expect(onClick).toHaveBeenCalledOnce()
  })
})

describe("JsonBlock", () => {
  it("shows the value indented, under its name", () => {
    render(<JsonBlock value={{orderId: 7, lines: []}} aria-label="Input" className="mt-2"/>)
    const block = screen.getByLabelText("Input")
    expect(block.textContent).toBe('{\n  "orderId": 7,\n  "lines": []\n}')
    expect(block.className).toContain("mt-2")
  })
})
