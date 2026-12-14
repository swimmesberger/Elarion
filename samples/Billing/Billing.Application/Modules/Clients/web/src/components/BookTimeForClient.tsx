// The packaged time-tracking module's sheet, opened for the client of a row: the client is the booking target, so
// the sheet does not ask for it. The id is the one the Clients module's booking-target port gives the module.
import {BookTimeSheet} from "@acme/time-tracking"
import type {ClientRowActionProps} from "../points.js"

export function BookTimeForClient({client, onClose}: ClientRowActionProps) {
  return (
    <BookTimeSheet
      target={{id: client.id, name: client.name}}
      open
      onOpenChange={(open) => !open && onClose()}
    />
  )
}
