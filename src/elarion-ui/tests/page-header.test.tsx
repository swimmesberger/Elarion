import {describe, expect, it} from "vitest"
import {render, screen} from "@testing-library/react"
import {Badge, Button, PageHeader} from "../src/index.js"
import {providers, violations} from "./harness.js"

function before(first: Element, second: Element): boolean {
  return (first.compareDocumentPosition(second) & Node.DOCUMENT_POSITION_FOLLOWING) !== 0
}

describe("PageHeader", () => {
  it("reads in order: the way back, the title, its state, the description, the facts, the actions", async () => {
    const {container} = render(
      <PageHeader
        back={<a href="/packages">Packages</a>}
        icon={<svg data-testid="icon" aria-hidden/>}
        title="left-pad"
        status={<Badge>Deprecated</Badge>}
        description="Pads a text."
        meta={<><span>1.3.0</span><span>published today</span></>}
        actions={<><Button>Publish</Button><Button>Remove</Button></>}
      />,
      {wrapper: providers().wrapper}
    )
    const parts = [
      screen.getByRole("link", {name: "Packages"}),
      screen.getByTestId("icon"),
      screen.getByRole("heading", {level: 1, name: "left-pad"}),
      screen.getByText("Deprecated"),
      screen.getByText("Pads a text."),
      screen.getByText("1.3.0"),
      screen.getByRole("button", {name: "Publish"}),
    ]
    parts.slice(1).forEach((part, index) => expect(before(parts[index]!, part)).toBe(true))
    expect(await violations(container)).toEqual([])
  })

  it("leaves no empty place for a part that is not there", () => {
    const {container} = render(<PageHeader title="Tokens" back={false} description={undefined} meta={null} actions={false}/>, {wrapper: providers().wrapper})
    expect([...container.querySelectorAll("header *")].filter((element) => element.childNodes.length === 0)).toEqual([])
  })

  it("passes a header's own props on", () => {
    render(<PageHeader title="Tokens" className="mb-0" aria-label="Tokens"/>, {wrapper: providers().wrapper})
    const header = screen.getByLabelText("Tokens")
    expect(header.tagName).toBe("HEADER")
    expect(header.className).toBe("mb-0")
  })
})
