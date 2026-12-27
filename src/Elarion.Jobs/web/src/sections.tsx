// The module's own sections: links between the routes the module contributes, never a navigation of the shell. A
// section the caller may not read is not offered (FR-031). Links name the module and a path below its routes, so they
// follow wherever the application mounted them (ADR-0201).
import {cn} from "@swimmesberger/elarion-ui"
import {useCanCall, useLabels, useShell} from "@swimmesberger/elarion-ui-headless/react"
import {useJobsClient} from "./generated/module-client.js"
import {Modules} from "./generated/vocabulary.js"

export type Section = "jobs" | "queues" | "schedules" | "deadMessages"

/** The sections the caller may read, in their order. */
export function useReadableSections(): readonly Section[] {
  const client = useJobsClient()
  const jobs = useCanCall(client, "jobs.list").allowed
  const queues = useCanCall(client, "jobs.queues.list").allowed
  const schedules = useCanCall(client, "jobs.schedules.list").allowed
  const deadMessages = useCanCall(client, "jobs.deadMessages.list").allowed
  return [...(jobs ? ["jobs" as const] : []), ...(queues ? ["queues" as const] : []), ...(schedules ? ["schedules" as const] : []),
    ...(deadMessages ? ["deadMessages" as const] : [])]
}

const PATHS: Readonly<Record<Section, string>> = {jobs: "~/", queues: "~/queues", schedules: "~/schedules", deadMessages: "~/dead-messages"}

export function Sections({current}: { readonly current: Section }) {
  const labels = useLabels()
  const {navigation} = useShell()
  const sections = useReadableSections()
  if (sections.length < 2) return null
  return (
    <nav aria-label={labels.t("jobs.section.label")} className="mb-4 flex gap-1 border-b">
      {sections.map((section) => (
        <navigation.Link
          key={section}
          module={Modules.Jobs}
          to={PATHS[section]}
          aria-current={section === current ? "page" : undefined}
          className={cn(
            "-mb-px border-b-2 px-3 py-2 text-sm",
            section === current ? "border-primary font-medium text-foreground" : "border-transparent text-muted-foreground hover:text-foreground"
          )}
        >
          {labels.t(`jobs.section.${section}`)}
        </navigation.Link>
      ))}
    </nav>
  )
}
