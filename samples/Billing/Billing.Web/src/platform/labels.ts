// The app's labels: the texts of its own keys, on top of the defaults the UI packages ship for theirs
// (`elarion.*`). Navigation items, columns and fields name a key; a text with no entry here shows as it is.
import {createLabels} from "@swimmesberger/elarion-ui-headless"

export const labels = createLabels({
  messages: {
    "billing.nav.clients": "Clients",
    "billing.nav.invoices": "Invoices",
    "billing.invoices.sent": "Invoice email sent",
    "billing.invoices.sendFailed": "Invoice email failed",
  },
})
