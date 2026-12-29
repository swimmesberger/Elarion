// The public entry of the AuditTrail UI package: its manifest, its route factory and its labels. Nothing else is exported, not
// the client, a data hook or a page path; `exports` in package.json blocks deep imports. An application finds the package
// among its dependencies by the marker in package.json ("elarion": { "module": "AuditTrail" }) with the Vite plugin of
// @swimmesberger/elarion-contributions/vite, mounts the routes with one line and merges the labels.
import {ScrollText} from "lucide-react"
import {createContributionKit} from "@swimmesberger/elarion-contributions"
import {operationsSection, shellNavigation, shellRelatedLinks, shellSearchProviders} from "@swimmesberger/elarion-ui-headless/react"
import {Modules, Permissions, type ModuleVocabulary} from "./generated/vocabulary.js"
import {searchAuditTrail} from "./search.js"

export {routes} from "./routes.js"
export {labels, type AuditTrailLabel} from "./labels.js"

// The module's vocabulary, generated with its client from the module's schema: its name and the permissions its
// operations require, named like the operations (ADR-0141).
export type {ModuleName, PermissionName, ModuleVocabulary} from "./generated/vocabulary.js"
export {Modules, Permissions} from "./generated/vocabulary.js"

const {defineModule, contribute} = createContributionKit<ModuleVocabulary>()

const mayList = {permission: Permissions.auditTrail.list}

// Switched off with the backend module; everything shows to a caller who may list the entries. The related links put the way
// to the entries of a record and of a trace on every page that shows one (ADR-0317).
export const manifest = defineModule({
  name: Modules.AuditTrail,
  when: {module: Modules.AuditTrail},
  contributes: [
    contribute(shellNavigation, [
      {id: "auditTrail.entries", label: "auditTrail.nav", icon: ScrollText, to: "~/", section: operationsSection.id, order: 96, when: mayList},
    ]),
    contribute(shellRelatedLinks, [
      {
        id: "auditTrail.of-record", label: "auditTrail.related.record", icon: ScrollText, to: "~/?resource=$resource&id=$id",
        needs: ["resource", "id"], order: 96, when: mayList,
      },
      {id: "auditTrail.of-trace", label: "auditTrail.related.trace", icon: ScrollText, to: "~/?trace=$trace", needs: ["trace"], order: 97, when: mayList},
    ]),
    contribute(shellSearchProviders, [{id: "auditTrail.search", label: "auditTrail.nav", search: searchAuditTrail, when: mayList}]),
  ],
})
