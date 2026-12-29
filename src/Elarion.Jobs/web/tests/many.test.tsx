import {describe, expect, it} from "vitest"
import {screen, waitFor} from "@testing-library/react"
import {userEvent} from "@testing-library/user-event"
import {JobsPage} from "../src/JobsPage.js"
import {fakeServer, job, page, renderPage} from "./harness.js"

const counted = (matched: number, more = false) => ({
  retried: 0, notRetryable: 0, newerWaits: 0, recordedByParent: 0, notFound: 0, matched, more, next: more ? "next-1" : null,
})

function server(retry: (params: Record<string, unknown>) => unknown) {
  return fakeServer({"jobs.list": () => page([job()]), "jobs.retryMany": retry})
}

async function filterByName() {
  await screen.findByRole("table", {name: "Jobs"})
  await userEvent.type(screen.getByLabelText("Name"), "invoices.sendEmail")
  await userEvent.click(screen.getByRole("button", {name: "Apply"}))
}

describe("a change to many jobs", () => {
  it("is not offered without a filter, since the operation refuses an empty one", async () => {
    const fake = server(() => counted(0))
    renderPage(<JobsPage/>, {fetch: fake.fetch})
    await screen.findByRole("table", {name: "Jobs"})
    expect((screen.getByRole("button", {name: "Retry all"}) as HTMLButtonElement).disabled).toBe(true)
    expect(screen.getByText("Set a filter to change many jobs at once.")).toBeTruthy()
  })

  it("says how many jobs the filter holds before it asks, and changes nothing when the operator declines", async () => {
    const fake = server((params) => params.countOnly === true ? counted(40) : counted(40))
    const view = renderPage(<JobsPage/>, {fetch: fake.fetch, confirm: () => false})
    await filterByName()

    await userEvent.click(screen.getByRole("button", {name: "Retry all"}))

    await waitFor(() => expect(view.confirms).toHaveLength(1))
    expect(fake.of("jobs.retryMany")).toEqual([
      {method: "jobs.retryMany", params: {filter: {name: "invoices.sendEmail"}, countOnly: true}},
    ])
    expect(view.confirms[0].description).toBe(
      "The filter holds 40 failed, interrupted or cancelled jobs. Each waits again, due now.")
    expect(view.confirms[0].confirmLabel).toBe("Retry 40 jobs")
  })

  it.each([
    ["Retry all", "Retry this job?", "The filter holds 1 failed, interrupted or cancelled job. It waits again, due now.", "Retry 1 job"],
    ["Cancel all", "Cancel this job?", /^The filter holds 1 job that can be cancelled\./, "Cancel 1 job"],
  ])("asks about one job in the singular: %s", async (button, title, description, confirmLabel) => {
    const cancelled = {cancelled: 0, stopRequested: 0, alreadyEnded: 0, notFound: 0, matched: 1, more: false, next: null}
    const fake = fakeServer({"jobs.list": () => page([job()]), "jobs.retryMany": () => counted(1), "jobs.cancelMany": () => cancelled})
    const view = renderPage(<JobsPage/>, {fetch: fake.fetch, confirm: () => false})
    await filterByName()

    await userEvent.click(screen.getByRole("button", {name: button}))

    await waitFor(() => expect(view.confirms).toHaveLength(1))
    expect(view.confirms[0]).toMatchObject({title, confirmLabel})
    expect(view.confirms[0].description).toMatch(description)
  })

  it("after the confirmation sends the same filter, and shows the counts of the answer", async () => {
    const fake = server((params) => params.countOnly === true
      ? counted(40)
      : {retried: 38, notRetryable: 0, newerWaits: 2, recordedByParent: 3, notFound: 0, matched: 40, more: false, next: null})
    const view = renderPage(<JobsPage/>, {fetch: fake.fetch, confirm: () => true})
    await filterByName()

    await userEvent.click(screen.getByRole("button", {name: "Retry all"}))

    expect(await screen.findByText("Retried 38. Not retryable: 0. A newer job waits: 2. Left to their run: 3. Gone: 0.")).toBeTruthy()
    expect(fake.of("jobs.retryMany").map((call) => call.params)).toEqual([
      {filter: {name: "invoices.sendEmail"}, countOnly: true},
      {filter: {name: "invoices.sendEmail"}},
    ])
    expect(view.confirms).toHaveLength(1)
  })

  it("says when more jobs match than one call changes, and goes on after the jobs the call looked at", async () => {
    const fake = server((params) => params.countOnly === true
      ? counted(1000, true)
      : {retried: 1000, notRetryable: 0, newerWaits: 0, recordedByParent: 0, notFound: 0, matched: 1000, more: true, next: "next-1"})
    const view = renderPage(<JobsPage/>, {fetch: fake.fetch})
    await filterByName()

    await userEvent.click(screen.getByRole("button", {name: "Retry all"}))
    expect(await screen.findByText("More jobs match than one call changes.")).toBeTruthy()
    expect(view.confirms[0].description).toContain("more than 1,000")
    await userEvent.click(screen.getByRole("button", {name: "Go on with the next jobs"}))

    await waitFor(() => expect(fake.of("jobs.retryMany")).toHaveLength(4))
    expect(fake.of("jobs.retryMany")[2].params).toEqual({filter: {name: "invoices.sendEmail"}, after: "next-1", countOnly: true})
    expect(view.confirms).toHaveLength(2)
  })

  it("asks nothing when no job of the filter can be changed", async () => {
    const fake = server(() => counted(0))
    const view = renderPage(<JobsPage/>, {fetch: fake.fetch})
    await filterByName()
    await userEvent.click(screen.getByRole("button", {name: "Retry all"}))
    expect(await screen.findByText("No job of the filter can be changed this way.")).toBeTruthy()
    expect(view.confirms).toHaveLength(0)
    expect(fake.of("jobs.retryMany")).toHaveLength(1)
  })
})
