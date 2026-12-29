// The public entry of the Settings UI package: its manifest, its route factory and its labels. Nothing else is exported, not
// the client, a data hook or a page path; `exports` in package.json blocks deep imports. An application finds the package
// among its dependencies by the marker in package.json ("elarion": { "module": "Settings" }) with the Vite plugin of
// @swimmesberger/elarion-contributions/vite, mounts the routes with one line and merges the labels.
import {SlidersHorizontal} from "lucide-react"
import {createContributionKit} from "@swimmesberger/elarion-contributions"
import {operationsSection, shellNavigation, shellRecordPages, shellSearchProviders} from "@swimmesberger/elarion-ui-headless/react"
import {Modules, Permissions, type ModuleVocabulary} from "./generated/vocabulary.js"
import {searchSettings} from "./search.js"

export {routes} from "./routes.js"
export {labels, type SettingsLabel} from "./labels.js"

// The module's vocabulary, generated with its client from the module's schema: its name and the permissions its
// operations require, named like the operations (ADR-0141).
export type {ModuleName, PermissionName, ModuleVocabulary} from "./generated/vocabulary.js"
export {Modules, Permissions} from "./generated/vocabulary.js"

const {defineModule, contribute} = createContributionKit<ModuleVocabulary>()

const mayList = {permission: Permissions.settings.list}

// Switched off with the backend module; everything shows to a caller who may list the settings. The record page leads from an
// entry of the audit trail to the setting it is about (ADR-0317).
export const manifest = defineModule({
  name: Modules.Settings,
  when: {module: Modules.Settings},
  contributes: [
    contribute(shellNavigation, [
      {id: "settings.all", label: "settings.nav", icon: SlidersHorizontal, to: "~/", section: operationsSection.id, order: 95, when: mayList},
    ]),
    contribute(shellRecordPages, [{id: "settings.setting", resource: "settings", to: "~/$id", when: mayList}]),
    contribute(shellSearchProviders, [{id: "settings.search", label: "settings.nav", search: searchSettings, when: mayList}]),
  ],
})
