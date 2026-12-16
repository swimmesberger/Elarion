// The public entry of the TimeTracking UI package: its manifest, its route factory, its labels and its UI entry, the
// book-time sheet another module's page may open. Nothing else is exported; `exports` in package.json blocks deep
// imports. An application finds it among its dependencies by the marker in package.json
// ("elarion": { "module": "TimeTracking" }) with the Vite plugin of @swimmesberger/elarion-contributions/vite.
import {Clock} from "lucide-react"
import {createContributionKit} from "@swimmesberger/elarion-contributions"
import {shellNavigation} from "@swimmesberger/elarion-ui-headless/react"
import {Modules, Permissions, type ModuleVocabulary} from "./generated/vocabulary.js"

export {routes} from "./routes.js"
export {labels, type TimeTrackingLabel} from "./labels.js"
export {BookTimeSheet, type BookTimeSheetProps, type BookingTargetRef} from "./BookTimeSheet.js"

// The module's vocabulary, generated with its client from the module's schema (spec 0049): its name and the permissions
// its operations require, named like the operations (ADR-0141). A `when` clause naming anything else does not compile.
// The application's vocabulary, generated from the host that composes the module, contains them.
export type {ModuleName, PermissionName, ModuleVocabulary} from "./generated/vocabulary.js"
// Its vocabulary constants too, so a module that gates on TimeTracking names its capabilities typed (ADR-0214, 2.5).
export {Modules, Permissions} from "./generated/vocabulary.js"

const {defineModule, contribute} = createContributionKit<ModuleVocabulary>()

// Switched off with the backend module; the navigation item shows to a caller who may list entries. Its target is
// relative to the module's routes ("~/"): the application's registry resolves it against where the application mounted
// them (ADR-0201), so `timeTracking(rootRoute, "hours")` moves the item with the pages.
export const manifest = defineModule({
  name: Modules.TimeTracking,
  when: {module: Modules.TimeTracking},
  contributes: [
    contribute(shellNavigation, [
      {
        id: "time-tracking.time",
        label: "timeTracking.nav.time",
        icon: Clock,
        to: "~/",
        order: 30,
        when: {permission: Permissions.timeTracking.listEntries},
      },
    ]),
  ],
})
