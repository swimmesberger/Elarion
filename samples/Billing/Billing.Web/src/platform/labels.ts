// The app's labels: the texts of its own keys and of the packaged modules it composes, on top of the defaults the UI
// packages ship for theirs (`elarion.*`). Navigation items, columns and fields name a key; a text with no entry here
// shows as it is. The locale and time zone are the app's: every date, number and duration the components show is
// formatted with them.
import {createLabels} from "@swimmesberger/elarion-ui-headless"
import {labels as timeTrackingLabels} from "@acme/time-tracking"
import {labels as clientsLabels} from "@billing/clients"
import {labels as invoicingLabels} from "@billing/invoicing"
import {labels as jobsLabels} from "@swimmesberger/elarion-jobs"

export const labels = createLabels({
  locale: "en-GB",
  timeZone: "Europe/Vienna",
  messages: {
    // A packaged module's labels come with it, in its own namespace...
    ...timeTrackingLabels,
    ...clientsLabels,
    ...invoicingLabels,
    ...jobsLabels,
    // ...and the app may say any of them its own way: here time is booked on clients.
    "timeTracking.column.target": "Client",
    "timeTracking.field.target": "Client",
  },
})
