import {describe, expect, it, vi} from "vitest"
import {render, screen} from "@testing-library/react"
import {userEvent} from "@testing-library/user-event"
import {Alert, Badge, Button, ErrorState} from "../src/index.js"
import {providers, violations} from "./harness.js"

const wrapper = () => providers().wrapper
const rpcError = (extra: object) => Object.assign(new Error("Boom"), {kind: "internal", code: "internal", ...extra})

describe("Alert", () => {
  it("shows its tone by an icon too, and does not interrupt a screen reader", () => {
    const {container} = render(<Alert variant="warning" title="The certificate ends soon">It ends on Friday.</Alert>, {wrapper: wrapper()})
    const alert = container.querySelector("[data-slot=alert]")!
    expect(alert.getAttribute("data-variant")).toBe("warning")
    expect(alert.querySelector("svg")!.getAttribute("aria-hidden")).toBe("true")
    expect(alert.textContent).toBe("The certificate ends soonIt ends on Friday.")
    expect(alert.hasAttribute("role")).toBe(false)
  })

  it("takes an icon of the page's own, or none", () => {
    const {container, rerender} = render(<Alert icon={<i data-testid="own"/>}>Text</Alert>, {wrapper: wrapper()})
    expect(screen.getByTestId("own")).toBeTruthy()
    expect(container.querySelector("svg")).toBeNull()
    rerender(<Alert icon={null}>Text</Alert>)
    expect(container.querySelector("svg")).toBeNull()
  })

  it("is heard when the page says so", () => {
    render(<Alert role="alert" variant="destructive">Not sent.</Alert>, {wrapper: wrapper()})
    expect(screen.getByRole("alert").textContent).toBe("Not sent.")
  })

  it("is dismissed from the keyboard, after its action", async () => {
    const onDismiss = vi.fn()
    const onRenew = vi.fn()
    render(<Alert action={<Button onClick={onRenew}>Renew</Button>} onDismiss={onDismiss}>Text</Alert>, {wrapper: wrapper()})
    await userEvent.tab()
    await userEvent.keyboard("{Enter}")
    expect(onRenew).toHaveBeenCalledOnce()
    await userEvent.tab()
    expect(document.activeElement).toBe(screen.getByRole("button", {name: "Dismiss"}))
    await userEvent.keyboard("{Enter}")
    expect(onDismiss).toHaveBeenCalledOnce()
  })

  it("has no accessibility violations", async () => {
    const {container} = render(
      <>
        <Alert variant="success" title="Saved" onDismiss={() => {}}>All of it.</Alert>
        <ErrorState compact error={rpcError({reference: "ref-1"})} onRetry={() => {}}/>
        <Badge variant="success">Done</Badge>
        <Badge variant="warning">Postponed</Badge>
      </>,
      {wrapper: wrapper()}
    )
    expect(await violations(container)).toEqual([])
  })
})

describe("the compact ErrorState", () => {
  it("shows nothing without an error, in both forms", () => {
    const {container} = render(<><ErrorState compact error={undefined}/><ErrorState error={null}/></>, {wrapper: wrapper()})
    expect(container.childElementCount).toBe(0)
  })

  it("says what went wrong by the error's kind, with its reference and a retry", async () => {
    const onRetry = vi.fn()
    render(<ErrorState compact error={rpcError({reference: "ref-1"})} onRetry={onRetry}/>, {wrapper: wrapper()})
    const alert = screen.getByRole("alert")
    expect(alert.dataset).toMatchObject({kind: "internal", variant: "destructive"})
    expect(alert.textContent).toContain("Something went wrong")
    expect(screen.getByRole("button", {name: "Copy the reference"})).toBeTruthy()
    await userEvent.click(screen.getByRole("button", {name: "Try again"}))
    expect(onRetry).toHaveBeenCalledOnce()
  })

  it("offers no retry where one cannot help", () => {
    render(<ErrorState compact error={rpcError({kind: "not_found", code: "not_found"})} onRetry={() => {}}/>, {wrapper: wrapper()})
    expect(screen.queryByRole("button")).toBeNull()
  })

  // Spec 0162, "Page and server do not fit together".
  it.each([true, false])("offers to reload a page that does not fit the server, and to try a query again (compact: %s)", async (compact) => {
    const reload = vi.fn()
    vi.stubGlobal("location", {reload})
    const onRetry = vi.fn()
    try {
      const {container} = render(
        <ErrorState compact={compact} error={rpcError({status: 404, kind: "not_found", code: "operation.not_found"})} onRetry={onRetry}/>,
        {wrapper: wrapper()}
      )
      const alert = screen.getByRole("alert")
      expect(alert.dataset.kind).toBe("contract_mismatch")
      expect(alert.textContent).toContain("This page and the server do not fit together")
      expect(await violations(container)).toEqual([])
      await userEvent.click(screen.getByRole("button", {name: "Try again"}))
      expect(onRetry).toHaveBeenCalledOnce()
      expect(reload).not.toHaveBeenCalled()
      await userEvent.click(screen.getByRole("button", {name: "Reload the page"}))
      expect(reload).toHaveBeenCalledOnce()
    } finally {
      vi.unstubAllGlobals()
    }
  })

  it("does not offer to send a command again that was carried out, and says that it was", () => {
    const refused = Object.assign(new Error("Boom"), {name: "RpcResultValidationError", readOnly: false})
    render(<ErrorState compact error={refused} onRetry={() => {}}/>, {wrapper: wrapper()})
    expect(screen.getByRole("alert").textContent).toContain("It was carried out")
    expect(screen.getAllByRole("button").map((button) => button.textContent)).toEqual(["Reload the page"])
  })

  it.each([true, false])("says the page's message instead of the kind's text (compact: %s)", (compact) => {
    render(<ErrorState compact={compact} error={rpcError({kind: "forbidden", code: "forbidden"})} message="Ask your administrator."/>, {wrapper: wrapper()})
    expect(screen.getByRole("alert").textContent).toBe("Ask your administrator.")
  })
})
