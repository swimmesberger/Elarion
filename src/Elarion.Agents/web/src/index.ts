// The public entry of the IndependentAgents UI package: its manifest, its route factory and its labels. Nothing else is exported;
// `exports` in package.json blocks deep imports. An application finds the package among its dependencies by the marker in
// package.json ("elarion": { "module": "IndependentAgents" }) with the Vite plugin of @swimmesberger/elarion-contributions/vite,
// mounts the routes with one line and merges the labels.
import {Sparkles} from "lucide-react"
import {createContributionKit} from "@swimmesberger/elarion-contributions"
import {operationsSection, shellNavigation, shellRecordPages} from "@swimmesberger/elarion-ui-headless/react"
import {Modules, Permissions, type ModuleVocabulary} from "./generated/vocabulary.js"

export {routes} from "./routes.js"
export {labels, type IndependentAgentsLabel} from "./labels.js"

// The module's vocabulary, generated with its client from the module's schema: its name and the permissions its
// operations require, named like the operations (ADR-0141).
export type {ModuleName, PermissionName, ModuleVocabulary} from "./generated/vocabulary.js"
export {Modules, Permissions} from "./generated/vocabulary.js"

const {defineModule, contribute} = createContributionKit<ModuleVocabulary>()

// Switched off with the backend module. The record pages lead from the audit trail, and from the page of a service account, to the
// agent and the task. An agent has the id of its account.
export const manifest = defineModule({
  name: Modules.IndependentAgents,
  when: {module: Modules.IndependentAgents},
  contributes: [
    contribute(shellNavigation, [{
      id: "independentAgents.all", label: "independentAgents.nav", icon: Sparkles, to: "~/", section: operationsSection.id, order: 94,
      when: {permission: Permissions.independentAgents.list},
    }]),
    contribute(shellRecordPages, [
      {id: "independentAgents.agent", resource: "independentAgents", to: "~/$id", when: {permission: Permissions.independentAgents.list}},
      {
        id: "independentAgents.task", resource: "independentAgents.tasks", to: "~/tasks/$id",
        when: {permission: Permissions["independentAgents.tasks"].get},
      },
    ]),
  ],
})
