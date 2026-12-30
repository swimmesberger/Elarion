// A checkbox that stands for several things shows apart whether all of them are chosen or some.
import {expect, it} from "vitest"
import {render, screen} from "@testing-library/react"
import {Checkbox} from "../src/index.js"

it("shows some of several as a line, and all of them as a tick", () => {
  const {rerender} = render(<Checkbox aria-label="All" checked="indeterminate"/>)
  const icon = () => screen.getByRole("checkbox").querySelector("svg")!.getAttribute("class")
  expect(screen.getByRole("checkbox").getAttribute("aria-checked")).toBe("mixed")
  expect(icon()).toContain("lucide-minus")
  rerender(<Checkbox aria-label="All" checked/>)
  expect(icon()).toContain("lucide-check")
})
