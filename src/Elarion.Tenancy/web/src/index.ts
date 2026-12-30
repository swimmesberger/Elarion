// The public entry of the Tenants UI package: its manifest, its route factory and its labels. Nothing else is exported;
// `exports` in package.json blocks deep imports. An application finds the package among its dependencies by the marker in
// package.json ("elarion": { "module": "Tenants" }) with the Vite plugin of @swimmesberger/elarion-contributions/vite, mounts
// the routes with one line and merges the labels.
import {Building2} from "lucide-react"
import {createContributionKit} from "@swimmesberger/elarion-contributions"
import {operationsSection, shellNavigation, shellRecordPages} from "@swimmesberger/elarion-ui-headless/react"
import {Modules, Permissions, type ModuleVocabulary} from "./generated/vocabulary.js"

export {routes} from "./routes.js"
export {labels, type TenantsLabel} from "./labels.js"

// The module's vocabulary, generated with its client from the module's schema: its name and the permissions its
// operations require, named like the operations (ADR-0141).
export type {ModuleName, PermissionName, ModuleVocabulary} from "./generated/vocabulary.js"
export {Modules, Permissions} from "./generated/vocabulary.js"

const {defineModule, contribute} = createContributionKit<ModuleVocabulary>()

const mayList = {permission: Permissions.tenants.list}

// Switched off with the backend module; it shows to a caller who may list the tenants. The record page leads from an entry of
// the audit trail to the tenant it is about.
export const manifest = defineModule({
  name: Modules.Tenants,
  when: {module: Modules.Tenants},
  contributes: [
    contribute(shellNavigation, [
      {id: "tenants.all", label: "tenants.nav", icon: Building2, to: "~/", section: operationsSection.id, order: 94, when: mayList},
    ]),
    contribute(shellRecordPages, [{id: "tenants.tenant", resource: "tenants", to: "~/", when: mayList}]),
  ],
})
