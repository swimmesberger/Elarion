import {describe, expect, it} from "vitest"
import {render, screen} from "@testing-library/react"
import {useCommand, useCommandForm} from "@swimmesberger/elarion-ui-headless/react"
import {CommandForm, Field, FormField, Input, SegmentedControl, type FieldControlProps} from "../src/index.js"
import {fakeClient, providers, violations} from "./harness.js"

const descriptionOf = (control: Element) =>
  (control.getAttribute("aria-describedby") ?? "").split(" ").filter(Boolean).map((id) => document.getElementById(id)?.textContent)

describe("Field", () => {
  it("names and describes its control without a form", () => {
    render(<Field label="Scope" description="Starts with an @.">{(control) => <Input {...control}/>}</Field>, {wrapper: providers().wrapper})
    const input = screen.getByRole("textbox", {name: "Scope"})
    expect(screen.getByLabelText("Scope")).toBe(input)
    expect(descriptionOf(input)).toEqual(["Starts with an @."])
    expect(input.getAttribute("aria-invalid")).toBe("false")
    expect(screen.queryByRole("alert")).toBeNull()
  })

  it("marks the control invalid, announces the error and keeps the description", () => {
    const field = (error?: string) => <Field label="Scope" description="Starts with an @." error={error}>{(control) => <Input {...control}/>}</Field>
    const {rerender} = render(field(), {wrapper: providers().wrapper})
    rerender(field("The scope is taken."))
    const input = screen.getByRole("textbox", {name: "Scope"})
    expect(input.getAttribute("aria-invalid")).toBe("true")
    expect(descriptionOf(input)).toEqual(["Starts with an @.", "The scope is taken."])
    expect(screen.getByRole("alert").textContent).toBe("The scope is taken.")
  })

  it("marks a required field, whose name stays the label's text", () => {
    render(<Field label="Scope" required>{(control) => <Input {...control}/>}</Field>, {wrapper: providers().wrapper})
    expect(screen.getByRole("textbox", {name: "Scope"}).getAttribute("aria-required")).toBe("true")
    expect(screen.getByTitle("Required")).toBeTruthy()
  })

  it("names a group, which a label's for does not", () => {
    render(
      <Field label="Format">
        {(control) => <SegmentedControl {...control} options={[{value: "npm", label: "npm"}]} value="npm" onValueChange={() => {}}/>}
      </Field>,
      {wrapper: providers().wrapper}
    )
    expect(screen.getByRole("radiogroup", {name: "Format"})).toBeTruthy()
  })

  it("wires a control as FormField does", () => {
    const seen: Record<string, FieldControlProps> = {}
    const {client} = fakeClient()
    function Both() {
      const form = useCommandForm(useCommand(client, "invoices.create"), {initialValues: {number: "", amountCents: 1}})
      return (
        <CommandForm form={form}>
          <FormField name="number" label="Number" description="Counts up.">
            {(_field, {name: _name, required: _required, ...control}) => {
              seen.form = control
              return <Input {...control}/>
            }}
          </FormField>
          <Field label="Number" description="Counts up." required>
            {(control) => {
              seen.plain = control
              return <Input {...control}/>
            }}
          </Field>
        </CommandForm>
      )
    }
    render(<Both/>, {wrapper: providers().wrapper})
    const withoutIds = (control: FieldControlProps | undefined) => JSON.stringify(control).replaceAll(control?.id ?? "", "id")
    expect(withoutIds(seen.form)).toBe(withoutIds(seen.plain))
  })

  it("has no accessibility violations, also with an error", async () => {
    const {container} = render(
      <Field label="Scope" description="Starts with an @." error="The scope is taken." required>{(control) => <Input {...control}/>}</Field>,
      {wrapper: providers().wrapper}
    )
    expect(await violations(container)).toEqual([])
  })
})
