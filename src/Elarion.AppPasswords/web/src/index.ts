// The public entry of the AppPasswords UI package: its manifest, its route factory and its labels. Nothing else is exported;
// `exports` in package.json blocks deep imports. An application finds the package among its dependencies by the marker in
// package.json ("elarion": { "module": "AppPasswords" }) with the Vite plugin of @swimmesberger/elarion-contributions/vite, mounts
// the routes with one line and merges the labels.
import {Bot} from "lucide-react"
import {createContributionKit} from "@swimmesberger/elarion-contributions"
import {operationsSection, shellNavigation, shellRecordPages} from "@swimmesberger/elarion-ui-headless/react"
import {Modules, Permissions, type ModuleVocabulary} from "./generated/vocabulary.js"

export {routes} from "./routes.js"
export {labels, type ServiceAccountsLabel} from "./labels.js"

// The module's vocabulary, generated with its client from the module's schema: its name and the permissions its
// operations require, named like the operations (ADR-0141).
export type {ModuleName, PermissionName, ModuleVocabulary} from "./generated/vocabulary.js"
export {Modules, Permissions} from "./generated/vocabulary.js"

const {defineModule, contribute} = createContributionKit<ModuleVocabulary>()

// Switched off with the backend module. The record page leads from an entry of the audit trail to the account it is about.
export const manifest = defineModule({
  name: Modules.AppPasswords,
  when: {module: Modules.AppPasswords},
  contributes: [
    contribute(shellNavigation, [{
      id: "serviceAccounts.all", label: "serviceAccounts.nav", icon: Bot, to: "~/", section: operationsSection.id, order: 93,
      when: {permission: Permissions.serviceAccounts.list},
    }]),
    contribute(shellRecordPages, [
      {id: "serviceAccounts.account", resource: "serviceAccounts", to: "~/$id", when: {permission: Permissions.serviceAccounts.get}},
    ]),
  ],
})
