// The public entry of the Workflows UI package: its manifest, its route factory and its labels. Nothing else is exported, not
// the client, a data hook or a page path; `exports` in package.json blocks deep imports. An application finds the package
// among its dependencies by the marker in package.json ("elarion": { "module": "Workflows" }) with the Vite plugin of
// @swimmesberger/elarion-contributions/vite, mounts the routes with one line and merges the labels.
import {Workflow} from "lucide-react"
import {createContributionKit} from "@swimmesberger/elarion-contributions"
import {operationsSection, shellNavigation, shellRecordPages, shellRelatedLinks, shellSearchProviders} from "@swimmesberger/elarion-ui-headless/react"
import {Modules, Permissions, type ModuleVocabulary} from "./generated/vocabulary.js"
import {searchRuns} from "./search.js"

export {routes} from "./routes.js"
export {labels, type WorkflowsLabel} from "./labels.js"

// The module's vocabulary, generated with its client from the module's schema: its name and the permissions its
// operations require, named like the operations (ADR-0141).
export type {ModuleName, PermissionName, ModuleVocabulary} from "./generated/vocabulary.js"
export {Modules, Permissions} from "./generated/vocabulary.js"

const {defineModule, contribute} = createContributionKit<ModuleVocabulary>()

const runs = Permissions["workflows.runs"]

// Switched off with the backend module. The record page makes a run a link on the pages of other modules, such as that of the job
// of a step; the related link leads from any record with a trace to the runs started in it; and the search finds a run by its key.
export const manifest = defineModule({
  name: Modules.Workflows,
  when: {module: Modules.Workflows},
  contributes: [
    contribute(shellNavigation, [
      {
        id: "workflows.all", label: "workflows.nav", icon: Workflow, to: "~/", section: operationsSection.id, order: 91,
        when: {permission: Permissions.workflows.list},
      },
    ]),
    contribute(shellRecordPages, [{id: "workflows.run", resource: "workflows.runs", to: "~/runs/$id", when: {permission: runs.get}}]),
    contribute(shellRelatedLinks, [
      {
        id: "workflows.of-trace", label: "workflows.related.trace", icon: Workflow, to: "~/runs?trace=$trace&from=$from&before=$before",
        needs: ["trace", "from", "before"], order: 91, when: {permission: runs.list},
      },
    ]),
    contribute(shellSearchProviders, [{id: "workflows.search", label: "workflows.nav", search: searchRuns, when: {permission: runs.get}}]),
  ],
})
