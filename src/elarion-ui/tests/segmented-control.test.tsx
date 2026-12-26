import {useState} from "react"
import {describe, expect, it, vi} from "vitest"
import {render, screen} from "@testing-library/react"
import {userEvent} from "@testing-library/user-event"
import {SegmentedControl} from "../src/index.js"
import {providers, violations} from "./harness.js"

type Format = "npm" | "nuget" | "oci"

const FORMATS = [
  {value: "npm", label: <><svg aria-hidden/>npm</>},
  {value: "nuget", label: "NuGet"},
  {value: "oci", label: "Images"},
] as const

function Formats({initial = "npm", onPick, disabled}: { readonly initial?: Format | null; readonly onPick?: (value: Format) => void; readonly disabled?: boolean }) {
  const [value, setValue] = useState<Format | null>(initial)
  return (
    <SegmentedControl
      aria-label="Format"
      options={FORMATS}
      value={value}
      disabled={disabled}
      onValueChange={(next) => {
        setValue(next)
        onPick?.(next)
      }}
    />
  )
}

const checked = () => screen.getAllByRole<HTMLInputElement>("radio").filter((radio) => radio.checked).map((radio) => radio.value)

describe("SegmentedControl", () => {
  it("is a named group of radio buttons with the current one checked", () => {
    render(<Formats initial="nuget"/>, {wrapper: providers().wrapper})
    expect(screen.getByRole("radiogroup", {name: "Format"})).toBeTruthy()
    expect(screen.getAllByRole("radio")).toHaveLength(3)
    expect(screen.getByRole<HTMLInputElement>("radio", {name: "NuGet"}).checked).toBe(true)
    expect(checked()).toEqual(["nuget"])
  })

  it("picks with the mouse, also through a label that is a node", async () => {
    const onPick = vi.fn()
    render(<Formats initial="oci" onPick={onPick}/>, {wrapper: providers().wrapper})
    await userEvent.click(screen.getByText("npm"))
    expect(onPick.mock.calls).toEqual([["npm"]])
    expect(checked()).toEqual(["npm"])
  })

  it("is one tab stop, on the current choice, and the arrow keys pick", async () => {
    const user = userEvent.setup()
    render(<><Formats initial="nuget"/><button>After</button></>, {wrapper: providers().wrapper})
    await user.tab()
    expect(document.activeElement).toBe(screen.getByRole("radio", {name: "NuGet"}))
    await user.keyboard("{ArrowRight}")
    expect(checked()).toEqual(["oci"])
    await user.keyboard("{ArrowRight}")
    expect(checked()).toEqual(["npm"])
    await user.keyboard("{ArrowLeft}")
    expect(checked()).toEqual(["oci"])
    await user.tab()
    expect(document.activeElement).toBe(screen.getByRole("button", {name: "After"}))
  })

  it("can have no choice yet, and is reached from the keyboard then", async () => {
    const user = userEvent.setup()
    render(<Formats initial={null}/>, {wrapper: providers().wrapper})
    expect(checked()).toEqual([])
    await user.tab()
    await user.keyboard(" ")
    expect(checked()).toEqual(["npm"])
  })

  it("keeps two controls on a page apart", async () => {
    render(<><Formats initial="npm"/><Formats initial="oci"/></>, {wrapper: providers().wrapper})
    expect(checked()).toEqual(["npm", "oci"])
  })

  it("picks nothing while disabled", async () => {
    const onPick = vi.fn()
    render(<Formats onPick={onPick} disabled/>, {wrapper: providers().wrapper})
    await userEvent.click(screen.getByRole("radio", {name: "Images"}), {pointerEventsCheck: 0})
    expect(onPick).not.toHaveBeenCalled()
  })

  it("is typed by its options' values", () => {
    render(
      <SegmentedControl
        aria-label="Order"
        options={[{value: "name", label: "Name"}, {value: "age", label: "Age"}]}
        // @ts-expect-error -- no option has this value
        value="size"
        onValueChange={(value) => {
          // @ts-expect-error -- the values are "name" and "age"
          if (value === "size") throw new Error()
        }}
      />,
      {wrapper: providers().wrapper}
    )
    expect(checked()).toEqual([])
  })

  it("has no accessibility violations", async () => {
    const {container} = render(<Formats/>, {wrapper: providers().wrapper})
    expect(await violations(container)).toEqual([])
  })
})
