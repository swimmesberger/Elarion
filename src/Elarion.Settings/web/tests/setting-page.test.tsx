// One setting and the form that changes it (spec 0163, FR-016 to FR-020 as the page shows them, FR-030 to FR-033).
import {describe, expect, it} from "vitest"
import {screen, waitFor, within} from "@testing-library/react"
import {userEvent} from "@testing-library/user-event"
import {fakeServer, member, open, OPERATE, problem, READ, setting} from "./harness.js"

const PATH = "/admin/settings/mail:retries"
const fact = (label: string) => screen.getByText(label, {selector: "dt"}).nextElementSibling!.textContent
const change = async (name = "Change") => userEvent.click(await screen.findByRole("button", {name}))
const save = () => userEvent.click(screen.getByRole("button", {name: "Save"}))

async function typeValue(text: string) {
  const input = screen.getByRole("spinbutton", {name: /New value/})
  await userEvent.clear(input)
  await userEvent.type(input, text)
}

describe("changing a setting", () => {
  it("stores the value with the version that was shown, and shows it as it is then", async () => {
    const server = fakeServer([setting({field: {minimum: "1", maximum: "10"}, value: 7, source: "Store", version: 3, changedAt: "2026-06-01T10:00:00Z"})])
    open(PATH, {fetch: server.fetch})

    await change()
    expect(fact("Allowed")).toBe("1 to 10.")
    await typeValue("11")
    await save()
    expect(await screen.findByText("Enter 10 or less.")).toBeTruthy()
    expect(server.of("settings.set")).toEqual([])
    await typeValue("8")
    await save()

    await waitFor(() => expect(screen.queryByRole("form")).toBeNull())
    expect(server.of("settings.set")).toEqual([{key: "mail:retries", value: 8, version: 3}])
    expect(fact("Value in force")).toBe("8")
    expect(fact("Comes from")).toBe("Set here")
    expect(fact("Set on")).toContain("1 Dec 2026")
  })

  it("shows what the server refuses at the member it is about", async () => {
    const smtp = setting({key: "mail:smtp", value: {host: "mx", port: 25}, field: {kind: "Record", members: [member("host", {kind: "Text"}), member("port", {})]}})
    const server = fakeServer([smtp], {
      "settings.set": () => problem(400, "settings.invalid_value", "Not valid.", {errors: {"value.host": ["No such host."]}}),
    })
    open("/admin/settings/mail:smtp", {fetch: server.fetch})

    await change()
    await save()
    const message = await screen.findByText("No such host.")
    expect(screen.getByRole("textbox", {name: /host/}).getAttribute("aria-describedby")).toContain(message.id)
  })

  it("shows the value in force beside what was typed after a conflict, and replaces it when saved again (FR-033)", async () => {
    const server = fakeServer([setting({field: {maximum: "10"}})])
    open(PATH, {fetch: server.fetch})

    await change()
    await typeValue("8")
    server.store("mail:retries", {value: 6, source: "Store", version: 1, changedAt: "2026-06-01T10:00:00Z"})
    await save()

    const alert = await screen.findByRole("alert")
    expect(alert.textContent).toContain("Somebody changed this setting while you were typing")
    expect(alert.textContent).toContain("Now in force: 6")
    expect((screen.getByRole("spinbutton") as HTMLInputElement).value).toBe("8")
    await save()
    await waitFor(() => expect(fact("Value in force")).toBe("8"))
    expect(server.of("settings.set").map(({version}) => version)).toEqual([0, 1])
  })

  it("says that the setting changed as soon as the page knows it, also in the second change", async () => {
    const server = fakeServer([setting()])
    const {queryClient} = open(PATH, {fetch: server.fetch})
    await change()
    await typeValue("8")
    await save()

    await waitFor(() => expect(screen.queryByRole("form")).toBeNull())
    await change()
    expect(screen.queryByRole("alert")).toBeNull()
    server.store("mail:retries", {value: 6, version: 2})
    await queryClient.invalidateQueries()
    expect((await screen.findByRole("alert")).textContent).toContain("Now in force: 6")
  })

  it("goes when the deployment pinned the setting in the meantime", async () => {
    const server = fakeServer([setting()], {"settings.set": () => problem(422, "settings.pinned", "The deployment pins it.", {data: {key: "mail:retries"}})})
    open(PATH, {fetch: server.fetch})
    await change()
    server.store("mail:retries", {access: "Pinned", source: "Configuration", configurationKey: "Mail:Retries", environmentVariable: "Mail__Retries"})
    await save()
    expect(await screen.findByText("The deployment pins this setting")).toBeTruthy()
    expect(screen.queryByRole("form")).toBeNull()
  })

  it("edits a value whose type has no form as JSON", async () => {
    const server = fakeServer([setting({key: "mail:hosts", field: {kind: "Json"}, value: ["a"]})])
    open("/admin/settings/mail:hosts", {fetch: server.fetch})
    await change()
    const input = screen.getByRole("textbox", {name: /New value/})
    await userEvent.clear(input)
    await userEvent.type(input, "[[\"b\"")
    await save()
    expect(await screen.findByText("This is not valid JSON.")).toBeTruthy()
    await userEvent.type(input, "]")
    await save()
    await waitFor(() => expect(server.of("settings.set").map(({value}) => value)).toEqual([["b"]]))
  })

  it("is given up with Cancel", async () => {
    const server = fakeServer([setting()])
    open(PATH, {fetch: server.fetch})
    await change()
    await userEvent.click(screen.getByRole("button", {name: "Cancel"}))
    expect(screen.queryByRole("form")).toBeNull()
    expect(server.of("settings.set")).toEqual([])
  })
})

describe("a secret", () => {
  it("says since when it is set and is replaced without being shown", async () => {
    const server = fakeServer([
      setting({key: "mail:password", isSecret: true, value: null, source: "Store", version: 2, changedAt: "2026-06-01T10:00:00Z", field: {kind: "Text"}}),
    ])
    open("/admin/settings/mail:password", {fetch: server.fetch})

    await change("Replace")
    expect(fact("Value in force")).toBe("Set, not shown")
    expect(fact("Set on")).toContain("1 Jun 2026")
    const input = screen.getByLabelText<HTMLInputElement>(/New value/)
    expect([input.type, input.value]).toEqual(["password", ""])
    await userEvent.type(input, "s3cret")
    await save()
    await waitFor(() => expect(server.of("settings.set")).toEqual([{key: "mail:password", value: "s3cret", version: 2}]))
    await waitFor(() => expect(screen.queryByRole("form")).toBeNull())
    expect(document.body.innerHTML).not.toContain("s3cret")
  })
})

describe("resetting a setting", () => {
  it("asks first, and names the version", async () => {
    const server = fakeServer([setting({value: 7, source: "Store", version: 3})])
    open(PATH, {fetch: server.fetch})

    await userEvent.click(await screen.findByRole("button", {name: "Reset"}))
    await userEvent.click(within(await screen.findByRole("alertdialog")).getByRole("button", {name: "Reset"}))

    await waitFor(() => expect(fact("Value in force")).toBe("5"))
    expect(server.of("settings.reset")).toEqual([{key: "mail:retries", version: 3}])
    expect(screen.queryByRole("button", {name: "Reset"})).toBeNull()
  })

  it("shows the setting as it is now when somebody else changed it", async () => {
    const server = fakeServer([setting({value: 7, source: "Store", version: 3})])
    open(PATH, {fetch: server.fetch})
    await userEvent.click(await screen.findByRole("button", {name: "Reset"}))
    server.store("mail:retries", {value: 9, version: 4})
    await userEvent.click(within(await screen.findByRole("alertdialog")).getByRole("button", {name: "Reset"}))
    expect(await screen.findByText("Something changed in the meantime")).toBeTruthy()
    await waitFor(() => expect(fact("Value in force")).toBe("9"))
  })
})

describe("what a person may not change", () => {
  it("is shown without a control to a person who may only look", async () => {
    open(PATH, {fetch: fakeServer([setting({source: "Store", version: 1})]).fetch, permissions: READ})
    await screen.findByText("Value in force")
    expect(screen.queryAllByRole("button")).toEqual([])
  })

  it("is shown with where the deployment pins it", async () => {
    open(PATH, {
      fetch: fakeServer([setting({
        access: "Pinned", source: "Configuration", version: 4, configurationKey: "Elarion:Settings:mail:retries", environmentVariable: "Elarion__Settings__mail__retries",
      })]).fetch,
    })
    expect(await screen.findByText("The deployment pins this setting")).toBeTruthy()
    expect(fact("Configuration key")).toContain("Elarion:Settings:mail:retries")
    expect(fact("Environment variable")).toContain("Elarion__Settings__mail__retries")
    expect(screen.queryByRole("button", {name: /Change|Reset/})).toBeNull()
  })

  it("is shown as its module's own", async () => {
    open(PATH, {fetch: fakeServer([setting({access: "ModuleOnly"})]).fetch})
    expect(await screen.findByText("This setting is not changed here")).toBeTruthy()
    expect(screen.queryByRole("button", {name: "Change"})).toBeNull()
  })
})

describe("the page of a setting", () => {
  it("says why a value cannot be read, and lets a new one repair it", async () => {
    open(PATH, {fetch: fakeServer([setting({unreadableReason: "The key ring is lost.", value: null, source: "Store", version: 2})]).fetch})
    const alert = (await screen.findByText("The value cannot be read")).closest("[data-slot=alert]")!
    expect(alert.textContent).toContain("The key ring is lost.")
    expect(alert.textContent).toContain("A new value repairs it.")
    expect(screen.queryByText("Value in force")).toBeNull()
    expect(screen.getByRole("button", {name: "Change"})).toBeTruthy()
  })

  it("links to its audit entries where the person may read the trail", async () => {
    const {unmount} = open(PATH, {fetch: fakeServer([setting()]).fetch, permissions: [...OPERATE, "auditTrail.list"]})
    const link = await screen.findByRole("link", {name: "Audit entries"})
    expect(decodeURIComponent(link.getAttribute("href")!)).toBe("/admin/audit-trail?resource=settings&id=mail:retries")
    unmount()
    open(PATH, {fetch: fakeServer([setting()]).fetch})
    await screen.findByText("Value in force")
    expect(screen.queryByRole("link", {name: "Audit entries"})).toBeNull()
  })

  it("says that there is no such setting", async () => {
    open("/admin/settings/mail:gone", {fetch: fakeServer([setting()]).fetch})
    expect(await screen.findByText("The application has no setting “mail:gone”.")).toBeTruthy()
  })
})
