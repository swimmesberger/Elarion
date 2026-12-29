// The public entry of the Clients UI package (ADR-0214): its manifest, route factory, labels, extension point,
// vocabulary and UI entries (the client field, the client link). Never its client, a data hook, or a path of its pages.
import {Clock, Users} from "lucide-react"
import {lazy} from "react"
import {shellNavigation, shellRecordPages, shellSearchProviders} from "@swimmesberger/elarion-ui-headless/react"
import {Modules as TimeTrackingModules, Permissions as TimeTrackingPermissions} from "@acme/time-tracking"
import {Modules, Permissions} from "./generated/vocabulary.js"
import {contribute, defineModule} from "./kit.js"
import {clientRowActions} from "./points.js"
import {searchClients} from "./search.js"

export {routes} from "./routes.js"
export {labels, type ClientsLabel} from "./labels.js"
export {clientRowActions, type ClientRow, type ClientRowAction, type ClientRowActionProps} from "./points.js"
export {ClientField, type ClientFieldProps} from "./ClientField.js"
export {ClientLink, type ClientLinkProps} from "./ClientLink.js"
export {Modules, Permissions, Flags} from "./generated/vocabulary.js"
export type {ModuleName, PermissionName, FlagName, ModuleVocabulary} from "./generated/vocabulary.js"

export const manifest = defineModule({
  name: Modules.Clients,
  when: {module: Modules.Clients},
  contributes: [
    contribute(shellNavigation, [
      {
        id: "clients",
        label: "clients.nav.clients",
        icon: Users,
        to: "~/",
        order: 10,
        when: {permission: Permissions.clients.list},
      },
    ]),
    // Where a page of another module, such as the audit trail's, names a client by id, this makes it a link.
    contribute(shellRecordPages, [{id: "clients.client", resource: "clients", to: "~/$id", when: {permission: Permissions.clients.list}}]),
    contribute(shellSearchProviders, [
      {id: "clients.search", label: "clients.nav.clients", search: searchClients, order: 10, when: {permission: Permissions.clients.list}},
    ]),
    contribute(clientRowActions, [
      {
        id: "clients.book-time",
        label: "clients.bookTime",
        icon: Clock,
        component: lazy(() =>
          import("./components/BookTimeForClient.js").then((m) => ({default: m.BookTimeForClient}))
        ),
        when: {module: TimeTrackingModules.TimeTracking, permission: TimeTrackingPermissions.timeTracking.book},
      },
    ]),
  ],
})
