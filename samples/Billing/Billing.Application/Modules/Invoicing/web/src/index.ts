// The public entry of the Invoicing UI package (ADR-0214): its manifest, route factory and labels. Invoicing
// contributes to the Clients module's row-action point, importing the token from Clients' public entry.
import {FilePlus2, ReceiptText} from "lucide-react"
import {lazy} from "react"
import {shellNavigation, shellSearchProviders} from "@swimmesberger/elarion-ui-headless/react"
import {clientRowActions} from "@billing/clients"
import {Modules, Permissions} from "./generated/vocabulary.js"
import {contribute, defineModule} from "./kit.js"
import {searchInvoices} from "./search.js"

export {routes} from "./routes.js"
export {labels, type InvoicingLabel} from "./labels.js"
export {Modules, Permissions} from "./generated/vocabulary.js"
export type {ModuleName, PermissionName, ModuleVocabulary} from "./generated/vocabulary.js"

export const manifest = defineModule({
  name: Modules.Invoicing,
  when: {module: Modules.Invoicing},
  contributes: [
    contribute(shellNavigation, [
      {
        id: "invoices",
        label: "invoicing.nav.invoices",
        icon: ReceiptText,
        to: "~/",
        order: 20,
        when: {permission: Permissions.invoices.list},
      },
    ]),
    contribute(shellSearchProviders, [
      {id: "invoices.search", label: "invoicing.nav.invoices", search: searchInvoices, order: 20, when: {permission: Permissions.invoices.list}},
    ]),
    contribute(clientRowActions, [
      {
        id: "invoicing.create-invoice",
        label: "New invoice for this client",
        icon: FilePlus2,
        component: lazy(() =>
          import("./components/CreateInvoiceForClient.js").then((m) => ({default: m.CreateInvoiceForClient}))
        ),
        when: {permission: Permissions.invoices.create},
      },
    ]),
  ],
})
