import {describe, expect, it} from "vitest"
import {render, screen, waitFor} from "@testing-library/react"
import {userEvent} from "@testing-library/user-event"
import {createLabels, defineElarionClient, valueFieldSchema, valueToSend, type ValueField} from "@swimmesberger/elarion-ui-headless"
import {createShell, ShellProvider, useCommand, useCommandForm} from "@swimmesberger/elarion-ui-headless/react"
import {QueryClient, QueryClientProvider} from "@tanstack/react-query"
import {CommandForm, ValueFormField} from "../src/index.js"
import {capabilities, violations} from "./harness.js"

interface Methods {
  "values.set": { params: { value: unknown }; result: { value: unknown } }
}

const SMTP: ValueField = {
  kind: "Record", isRequired: true,
  members: [
    {name: "host", kind: "Text", isRequired: true, minLength: 1, maxLength: 80, description: "The server's name."},
    {name: "port", kind: "Integer", minimum: "1", maximum: "65535"},
    {name: "security", kind: "Choice", isRequired: true, choices: [{value: 0, name: "None"}, {value: 1, name: "Tls"}]},
  ],
}

function renderField(field: ValueField, value: unknown, options: {
  readonly messages?: Readonly<Record<string, string>>
  readonly refuse?: Readonly<Record<string, readonly string[]>>
  readonly secret?: boolean
} = {}) {
  const sent: unknown[] = []
  const client = defineElarionClient<Methods>({
    call: (async (_method: string, params: { value: unknown }) => {
      sent.push(params.value)
      if (options.refuse !== undefined) {
        throw Object.assign(new Error("Not valid."), {name: "RpcError", kind: "validation", status: 400, code: "validation", data: {fieldErrors: options.refuse}})
      }
      return params
    }) as never,
    methodInfo: {},
  })
  function Page() {
    const command = useCommand(client, "values.set", {notifyErrors: false})
    const form = useCommandForm(command, {
      initialValues: {value}, resetOnSuccess: false, schema: valueFieldSchema("value", field),
      toParams: (values) => ({value: valueToSend(field, values.value)}),
    })
    return (
      <CommandForm form={form} submitLabel="Save">
        <ValueFormField field={field} name="value" label="The value" labelPrefix="settings.mail" secret={options.secret}/>
      </CommandForm>
    )
  }
  const shell = createShell({
    capabilities: capabilities([]), transport: {rpcUrl: "/rpc"},
    labels: createLabels({locale: "en", timeZone: "Europe/Vienna", messages: options.messages}),
  })
  const view = render(
    <QueryClientProvider client={new QueryClient()}><ShellProvider value={shell}><Page/></ShellProvider></QueryClientProvider>
  )
  return {...view, sent, save: () => userEvent.click(screen.getByRole("button", {name: "Save"}))}
}

describe("A value field asks for what its declaration says", () => {
  it("sends a number as a number and shows its limits", async () => {
    const {sent, save} = renderField({kind: "Integer", isRequired: true, minimum: "1", maximum: "10"}, 5)
    const input = screen.getByRole("spinbutton", {name: /The value/})
    expect(screen.getByText("1 to 10.")).toBeTruthy()
    await userEvent.clear(input)
    await userEvent.type(input, "11")
    await save()
    expect(await screen.findByText("Enter 10 or less.")).toBeTruthy()
    expect(sent).toEqual([])
    await userEvent.clear(input)
    await userEvent.type(input, "7")
    await save()
    await waitFor(() => expect(sent).toEqual([7]))
  })

  it("offers yes, no and nothing for a boolean that may be left out", async () => {
    const {sent, save} = renderField({kind: "Boolean"}, undefined)
    expect((screen.getByRole("radio", {name: "Not set"}) as HTMLInputElement).checked).toBe(true)
    await userEvent.click(screen.getByRole("radio", {name: "No"}))
    await save()
    await waitFor(() => expect(sent).toEqual([false]))
  })

  it("reads a duration to the second and refuses a text that is none", async () => {
    const {sent, save} = renderField({kind: "Duration", isRequired: true}, "00:01:00")
    const input = screen.getByRole("textbox", {name: /The value/})
    await userEvent.clear(input)
    await userEvent.type(input, "soon")
    await save()
    expect(await screen.findByText("Enter a duration like 30s, 1h 30m or 01:30:00.")).toBeTruthy()
    expect(sent).toEqual([])
    await userEvent.clear(input)
    await userEvent.type(input, "30s")
    await save()
    await waitFor(() => expect(sent).toEqual(["00:00:30"]))
  })

  it("takes a value no form can ask for as JSON", async () => {
    const {sent, save} = renderField({kind: "Json", isRequired: true}, ["a"])
    const input = screen.getByRole("textbox", {name: /The value/})
    await userEvent.clear(input)
    await userEvent.type(input, "[[1, 2")
    await save()
    expect(await screen.findByText("This is not valid JSON.")).toBeTruthy()
    await userEvent.type(input, "]")
    await save()
    await waitFor(() => expect(sent).toEqual([[1, 2]]))
  })

  it("shows what the server says about a part of a JSON value, until the value changes", async () => {
    const {save} = renderField({kind: "Json", isRequired: true}, [{port: 0}], {refuse: {"value[0].port": ["Between 1 and 9."]}})
    await save()
    expect((await screen.findByRole("alert")).textContent).toBe("[0].port Between 1 and 9.")
    await userEvent.type(screen.getByRole("textbox", {name: /The value/}), " ")
    expect(screen.queryByRole("alert")).toBeNull()
  })

  it("reads a point in time in the shell's time zone", async () => {
    const {sent, save, container} = renderField({kind: "DateTime", isRequired: true}, "2026-07-01T10:00:00Z")
    expect((container.querySelector("input[type=datetime-local]") as HTMLInputElement).value).toMatch(/^2026-07-01T12:00/)
    await save()
    await waitFor(() => expect(sent).toEqual(["2026-07-01T10:00:00Z"]))
  })

  it("keeps the lines of a text without a short limit", () => {
    renderField({kind: "Text"}, "one\ntwo")
    expect((screen.getByRole("textbox", {name: /The value/}) as HTMLTextAreaElement).value).toBe("one\ntwo")
  })

  it("hides a secret while it is typed", () => {
    renderField({kind: "Text"}, undefined, {secret: true})
    expect((screen.getByLabelText(/The value/) as HTMLInputElement).type).toBe("password")
  })
})

describe("A record has a field for each member", () => {
  it("sends the members and leaves out what is empty, so its default holds", async () => {
    const {sent, save} = renderField(SMTP, {host: "mail.example", port: 25, security: 1})
    await userEvent.clear(screen.getByRole("spinbutton", {name: /port/}))
    await save()
    await waitFor(() => expect(sent).toHaveLength(1))
    expect(JSON.parse(JSON.stringify(sent[0]))).toEqual({host: "mail.example", security: 1})
  })

  it("shows the server's message at its member", async () => {
    const {save} = renderField(SMTP, {host: "mail.example", port: 25, security: 1}, {refuse: {"value.host": ["Unknown host."]}})
    await save()
    const message = await screen.findByText("Unknown host.")
    expect(screen.getByRole("textbox", {name: /host/}).getAttribute("aria-describedby")).toContain(message.id)
  })

  it("uses the application's words where it has some", () => {
    renderField(SMTP, {host: "", port: 25, security: 1}, {
      messages: {"settings.mail.host.label": "Server", "settings.mail.security.choice.Tls": "Encrypted"},
    })
    expect(screen.getByRole("textbox", {name: /Server/})).toBeTruthy()
    expect(screen.getByText("The server's name. Up to 80 characters.")).toBeTruthy()
    expect(screen.getByRole("combobox", {name: /security/}).textContent).toBe("Encrypted")
  })

  it("has no accessibility violation", async () => {
    const {container} = renderField(SMTP, {host: "mail.example", port: 25, security: 1})
    expect(await violations(container)).toEqual([])
  })
})
