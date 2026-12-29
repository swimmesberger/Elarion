// The public entry of the Jobs UI package: its manifest, its route factory and its labels. Nothing else is exported, not
// the client, a data hook or a page path; `exports` in package.json blocks deep imports. An application finds the
// package among its dependencies by the marker in package.json ("elarion": { "module": "Jobs" }) with the Vite plugin
// of @swimmesberger/elarion-contributions/vite, mounts the routes with one line and merges the labels.
import {ListChecks} from "lucide-react"
import {createContributionKit} from "@swimmesberger/elarion-contributions"
import {operationsSection, shellNavigation, shellRecordPages, shellRelatedLinks, shellSearchProviders} from "@swimmesberger/elarion-ui-headless/react"
import {Modules, Permissions, type ModuleVocabulary} from "./generated/vocabulary.js"
import {searchJobs} from "./search.js"

export {routes} from "./routes.js"
export {labels, type JobsLabel} from "./labels.js"

// The module's vocabulary, generated with its client from the module's schema: its name and the permissions its
// operations require, named like the operations (ADR-0141).
export type {ModuleName, PermissionName, ModuleVocabulary} from "./generated/vocabulary.js"
export {Modules, Permissions} from "./generated/vocabulary.js"

const {defineModule, contribute} = createContributionKit<ModuleVocabulary>()

// Switched off with the backend module; the navigation item shows to a caller who may list the jobs. Its target is
// relative to the module's routes ("~/"), resolved against where the application mounted them (ADR-0201), so
// `jobs(adminRoute, "operations")` moves the item with the pages. Its id, `jobs.jobs`, is what an application places it
// by (ADR-0216). The record pages make a job, a queue or a schedule a link on the pages of other modules, and the search
// provider finds a job by its id, its key or its trace (ADR-0317). The related link leads from any record with a trace to
// the jobs enqueued in it.
export const manifest = defineModule({
  name: Modules.Jobs,
  when: {module: Modules.Jobs},
  contributes: [
    contribute(shellNavigation, [
      {
        id: "jobs.jobs",
        label: "jobs.nav.jobs",
        icon: ListChecks,
        to: "~/",
        section: operationsSection.id,
        order: 90,
        when: {permission: Permissions.jobs.list},
      },
    ]),
    contribute(shellRecordPages, [
      {id: "jobs.job", resource: "jobs", to: "~/$id", when: {permission: Permissions.jobs.get}},
      {id: "jobs.queue", resource: "jobs.queues", to: "~/queues", when: {permission: Permissions["jobs.queues"].list}},
      {id: "jobs.schedule", resource: "jobs.schedules", to: "~/schedules", when: {permission: Permissions["jobs.schedules"].list}},
    ]),
    contribute(shellRelatedLinks, [
      {
        id: "jobs.of-trace", label: "jobs.related.trace", icon: ListChecks, to: "~/?trace=$trace&from=$from&before=$before",
        needs: ["trace", "from", "before"], order: 90, when: {permission: Permissions.jobs.list},
      },
    ]),
    contribute(shellSearchProviders, [
      {id: "jobs.search", label: "jobs.nav.jobs", search: searchJobs, when: {permission: Permissions.jobs.get}},
    ]),
  ],
})
