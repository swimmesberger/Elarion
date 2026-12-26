import {describe, expect, it} from "vitest"
import {render, screen, within} from "@testing-library/react"
import {createLabels} from "@swimmesberger/elarion-ui-headless"
import {useList} from "@swimmesberger/elarion-ui-headless/react"
import {Button, DataTable, Fact, Facts, Progress, RelativeTime, defineColumns} from "../src/index.js"
import {fakeClient, providers, violations} from "./harness.js"

const minutesAgo = (minutes: number) => new Date(Date.now() - minutes * 60_000 - 40_000).toISOString()

describe("RelativeTime", () => {
  const labels = createLabels({locale: "de", timeZone: "Europe/Vienna"})

  it("shows how long ago it was and the exact time, in the shell's locale and time zone", () => {
    const value = minutesAgo(5)
    const {container} = render(<RelativeTime value={value}/>, {wrapper: providers({labels}).wrapper})
    const time = container.querySelector("time")!
    expect(time.textContent).toBe(`vor 5 Minuten ${labels.formatDateTime(value)}`)
    expect(time.dateTime).toBe(value)
    expect(time.title).toBe("")
  })

  it("leaves the exact time to its title when the page shows it elsewhere", () => {
    const value = minutesAgo(5)
    const {container} = render(<RelativeTime value={value} exact={false}/>, {wrapper: providers({labels}).wrapper})
    expect(container.textContent).toBe("vor 5 Minuten")
    expect(container.querySelector("time")!.title).toBe(labels.formatDateTime(value))
  })

  it("is a column of the data table, empty without a time", async () => {
    const rows = [{id: "a", sentAt: minutesAgo(5)}, {id: "b", sentAt: null}]
    const {client} = fakeClient(async () => ({items: rows, total: 2, hasNext: false, hasPrevious: false}))
    function Sent() {
      const list = useList(client, "invoices.list")
      const columns = defineColumns<(typeof rows)[number]>((c) => [c.relativeTime("sentAt", {label: "Sent", exact: false})])
      return <DataTable list={list as never} columns={columns} label="Sent"/>
    }
    render(<Sent/>, {wrapper: providers().wrapper})
    await screen.findByText("5 minutes ago")
    expect(screen.getAllByRole("cell").map((cell) => cell.textContent)).toEqual(["5 minutes ago", ""])
  })
})

describe("Facts", () => {
  it("is a description list whose action belongs to its value", () => {
    render(
      <Facts aria-label="Job">
        <Fact label="Queue">mail</Fact>
        <Fact label="elarion.action.retry" action={<Button>Change</Button>}>never</Fact>
      </Facts>,
      {wrapper: providers().wrapper}
    )
    expect(screen.getAllByRole("term").map((term) => term.textContent)).toEqual(["Queue", "Try again"])
    const [first, second] = screen.getAllByRole("definition")
    expect(first!.textContent).toBe("mail")
    expect(within(second!).getByRole("button", {name: "Change"})).toBeTruthy()
  })
})

describe("Progress", () => {
  it("tells its name and its share in the shell's locale", () => {
    render(<Progress value={2} max={5} aria-label="Import"/>, {wrapper: providers({labels: createLabels({locale: "de"})}).wrapper})
    const bar = screen.getByRole("progressbar", {name: "Import"})
    expect(bar.getAttribute("aria-valuenow")).toBe("2")
    expect(bar.getAttribute("aria-valuetext")).toBe(createLabels({locale: "de"}).formatNumber(0.4, {style: "percent"}))
    expect((bar.firstElementChild as HTMLElement).style.width).toBe("40%")
  })

  it.each([[140, "100", "100%"], [-3, "0", "0%"]])("limits %i to its range", (value, now, width) => {
    render(<Progress value={value} aria-label="Import"/>, {wrapper: providers().wrapper})
    const bar = screen.getByRole("progressbar")
    expect(bar.getAttribute("aria-valuenow")).toBe(now)
    expect((bar.firstElementChild as HTMLElement).style.width).toBe(width)
  })

  it("tells no number while nobody knows the share", () => {
    render(<Progress value={null} aria-label="Import"/>, {wrapper: providers().wrapper})
    const bar = screen.getByRole("progressbar", {name: "Import"})
    expect([bar.getAttribute("aria-valuenow"), bar.getAttribute("aria-valuetext")]).toEqual([null, null])
    expect(bar.dataset.state).toBe("indeterminate")
  })

  it("needs a name", () => {
    // @ts-expect-error a bar without a name says nothing to a screen reader
    const nameless = <Progress value={1}/>
    expect(nameless).toBeTruthy()
  })
})

it("has no accessibility violations", async () => {
  const {container} = render(
    <Facts>
      <Fact label="Sent" action={<Button>Send again</Button>}><RelativeTime value={minutesAgo(5)}/></Fact>
      <Fact label="Progress"><Progress value={40} aria-label="Import"/></Fact>
    </Facts>,
    {wrapper: providers().wrapper}
  )
  expect(await violations(container)).toEqual([])
})
