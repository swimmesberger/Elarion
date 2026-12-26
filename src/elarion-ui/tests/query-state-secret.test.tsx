import {useState} from "react"
import {describe, expect, it, vi} from "vitest"
import {render, screen, waitFor} from "@testing-library/react"
import {userEvent} from "@testing-library/user-event"
import {useCommand, useCommandForm} from "@swimmesberger/elarion-ui-headless/react"
import {CommandForm, Field, QueryState, SecretField, SecretInput, type SecretInputProps} from "../src/index.js"
import {fakeClient, providers, violations} from "./harness.js"

const wrapper = () => providers().wrapper
const error = Object.assign(new Error("Boom"), {kind: "internal", code: "internal"})

describe("QueryState", () => {
  const refetch = vi.fn()
  const show = (query: {data?: string; error?: unknown}, props = {}) =>
    render(<QueryState query={{data: undefined, error: null, refetch, ...query}} {...props}>{(data) => <p>{data}</p>}</QueryState>, {wrapper: wrapper()})

  it("says that it loads, with the page's placeholder if it has one", () => {
    const {container, unmount} = show({})
    expect(screen.getByRole("status").textContent).toBe("Loading…")
    expect(container.querySelector("[data-slot=skeleton]")).toBeTruthy()
    unmount()
    show({}, {loading: <i data-testid="own"/>})
    expect(screen.getByTestId("own")).toBeTruthy()
  })

  it("shows why it failed, and tries again", async () => {
    show({error})
    expect(screen.getByRole("alert").dataset.kind).toBe("internal")
    await userEvent.click(screen.getByRole("button", {name: "Try again"}))
    expect(refetch).toHaveBeenCalledOnce()
  })

  it("keeps the data when a later query fails", () => {
    show({data: "Loaded", error}, {message: () => "It is older."})
    expect(screen.getByText("Loaded")).toBeTruthy()
    expect(screen.getByRole("alert").textContent).toContain("It is older.")
  })

  it("shows data that is empty", () => {
    const {container} = show({data: ""})
    expect(container.querySelector("p")).toBeTruthy()
    expect(screen.queryByRole("status")).toBeNull()
  })
})

describe("SecretInput", () => {
  function Secret(props: Partial<SecretInputProps>) {
    const [value, setValue] = useState("s3cret")
    return <Field label="Token">{(control) => <SecretInput {...control} value={value} onChange={(event) => setValue(event.target.value)} {...props}/>}</Field>
  }
  const input = () => screen.getByLabelText<HTMLInputElement>("Token")

  it("is hidden until the person asks, from the keyboard too", async () => {
    render(<Secret/>, {wrapper: wrapper()})
    expect([input().type, input().autocomplete, input().getAttribute("spellcheck")]).toEqual(["password", "off", "false"])
    await userEvent.tab()
    await userEvent.tab()
    await userEvent.keyboard("{Enter}")
    expect(input().type).toBe("text")
    expect(screen.getByRole("button", {name: "Show the value"}).getAttribute("aria-pressed")).toBe("true")
    await userEvent.keyboard("{Enter}")
    expect(input().type).toBe("password")
  })

  it("is copied without being shown", async () => {
    const user = userEvent.setup()
    render(<Secret copy="the token" readOnly/>, {wrapper: wrapper()})
    await user.click(screen.getByRole("button", {name: "Copy the token"}))
    expect(await navigator.clipboard.readText()).toBe("s3cret")
    expect(input().type).toBe("password")
    await user.type(input(), "x")
    expect(input().value).toBe("s3cret")
  })

  it("has no accessibility violations", async () => {
    const {container} = render(<Secret copy="the token"/>, {wrapper: wrapper()})
    expect(await violations(container)).toEqual([])
  })
})

describe("SecretField", () => {
  it("is a field of a command form, with its messages", async () => {
    const {client, calls} = fakeClient()
    function Create() {
      const form = useCommandForm(useCommand(client, "invoices.create"), {initialValues: {number: "", amountCents: 1}})
      return <CommandForm form={form}><SecretField name="number" label="Token"/></CommandForm>
    }
    render(<Create/>, {wrapper: wrapper()})
    await userEvent.click(screen.getByRole("button", {name: "Save"}))
    const input = screen.getByLabelText<HTMLInputElement>(/Token/)
    await waitFor(() => expect(input.getAttribute("aria-invalid")).toBe("true"))
    await userEvent.type(input, "abc")
    expect(input.type).toBe("password")
    await userEvent.click(screen.getByRole("button", {name: "Save"}))
    await waitFor(() => expect(calls[0]?.params).toMatchObject({number: "abc"}))
  })
})
