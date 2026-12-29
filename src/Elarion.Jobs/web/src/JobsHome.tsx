// The module's first page: the jobs, or, for a caller who may not list them, the first section the caller may read.
// A list the caller may not read is not shown at all (FR-031).
import {DeadMessagesPage} from "./DeadMessagesPage.js"
import type {JobsAddress} from "./filter.js"
import {JobsPage} from "./JobsPage.js"
import {Forbidden, QueuesPage} from "./QueuesPage.js"
import {SchedulesPage} from "./SchedulesPage.js"
import {useReadableSections} from "./sections.js"

export function JobsHome({address = {}}: { readonly address?: JobsAddress }) {
  const [first] = useReadableSections()
  switch (first) {
    case "jobs": return <JobsPage key={JSON.stringify(address)} address={address}/>
    case "queues": return <QueuesPage/>
    case "schedules": return <SchedulesPage/>
    case "deadMessages": return <DeadMessagesPage/>
    default: return <Forbidden/>
  }
}
